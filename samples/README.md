# Sample export

Cleaned documents exported from a real crawl run, one [JSON Lines](https://jsonlines.org) file per
site: one document per line.

## The three real sites

| File | Documents | Notes |
|---|---:|---|
| `csu-catalog.jsonl` | 144 | **Site A, static.** Colorado State University, courses A-Z: the index and 143 subject pages, each listing its courses (code, title, credits, description, prerequisites). Field `subject`. |
| `mit-ocw.jsonl` | 200 | **Site B, JavaScript.** MIT OpenCourseWare: topic search pages (the course list is built by JavaScript) and course pages. Field `courseNumber` (for example `MAS.961 \| Fall 1998 \| Graduate`). |
| `uoft-artsci.jsonl` | 475 | **Site C, pagination.** University of Toronto Arts & Science calendar: 32 numbered course-search pages (about 20 courses each) and 443 course pages. The crawl was capped at 1,200 URLs; the rest were redirects and retired courses (404). |

All three were crawled once (December 2026), so every document is at version 1. Versioning is
shown on the test site below.

## The local test site

| File | Documents | Notes |
|---|---:|---|
| `testsite-catalog.jsonl` | 624 | 600 item pages and 24 listing pages, with the site fields `price`, `category`, `stock`, `sku` |
| `testsite-js.jsonl` | 31 | Pages rendered by JavaScript in the headless browser |
| `testsite-pages.jsonl` | 4 | **`/pages/opening-hours` has 3 versions** (the page was edited twice, with an incremental crawl after each edit) |
| `testsite-faults.jsonl` | 5 | The index, `/faults/ok`, and the three URLs that failed at first and then recovered (429, 503, one timeout). The 404, the robots-blocked page and the two always-failing URLs have no document. |

Course content belongs to the universities. MIT OpenCourseWare content is licensed
CC BY-NC-SA. These files are samples of the crawler's output for this assignment.

## Format

```jsonc
{
  "id": "01a242d7-…",                       // document id (stable across versions)
  "url": "http://testsite-pages:8080/pages/opening-hours",
  "site": "testsite-pages",
  "title": "Opening hours",
  "blocks": [                               // the cleaned content, in page order
    { "type": "heading", "text": "Opening hours", "level": 1 },
    { "type": "list", "ordered": false, "items": ["Monday to Friday: 9:00 to 19:00", "…"] },
    { "type": "paragraph", "text": "…" },
    { "type": "table", "headers": ["…"], "rows": [["…"]] }
  ],
  "fields": { "price": "$5.37" },           // site-specific values from sites.json selectors
  "contentHash": "6b0e…",                   // SHA-256 of title + blocks + fields
  "crawledAt": "2026-12-07T18:09:51Z",
  "version": 3,
  "isRemoved": false,
  "previousVersions": [                     // older versions, oldest first; empty for most documents
    { "version": 1, "title": "…", "contentHash": "…", "crawlId": "…", "crawledAt": "…", "blocks": [ … ], "fields": { … } },
    { "version": 2, … }
  ]
}
```

Empty values are left out: a `heading` block has no `items`, a `paragraph` has no `level`.

## Making a new export

```powershell
python scripts/export.py
```

The script logs in as `viewer`, calls `GET /export?site=<key>` for every configured site, writes
`samples/<site>.jsonl`, and checks that every document has the required fields
(`id`, `url`, `site`, `title`, `blocks`, `contentHash`, `crawledAt`, `version`).
`--site <key>` exports one site, `--out <folder>` writes somewhere else.

The API endpoint can also be called directly (Swagger: *Documents → GET /export*). It streams the
file, so memory use stays flat however large the site is. `includeRemoved=true` also exports pages
that have disappeared from the site.
