# Chunking (Phase 2)

Pages are cut into chunks along their Phase 1 structure (headings and blocks), never at a
fixed number of characters. Code: `Scraper.Core/Indexing/Chunker.cs`.

## Rules

1. **Heading path.** The chunker walks the blocks and keeps the headings in effect for each
   block (`Course Info > Departments`). A heading always stays with the content that follows it.
   Each chunk stores the path of its first content block. The headings at the start of a chunk
   are in that path, so they are not repeated in its text; later headings are lines of the text.
2. **Labels stay with their value.** A short paragraph with no final punctuation, such as
   Toronto's "Prerequisite" or "Exclusion", is kept with the block after it.
3. **One record stays whole.** A CSU page lists about 50 courses under one heading. On such
   sites a pattern in `config/sites.json` (`chunkStartPattern`) marks the paragraph that starts
   a record (`CS 165 CS2--Data Structures Credits: 4`). The course's description and
   prerequisites stay with it.
4. **Large pieces are cut only where it is safe:**
   - a table between rows, with the header row repeated (a row is never cut);
   - a list between items;
   - a long paragraph between sentences, each window repeating the previous one's last sentence.
5. **Packing.** These units are packed into chunks up to the size limit. With overlap, a
   chunk starts with the last unit of the one before it.
6. **Duplicates.** The same block twice in a row is kept once (OCW repeats its description).

What is embedded is the page title and the heading path (a first heading equal to the title
is not repeated), then the chunk text. For example:

```text
Computer Science-CS (CS) | Colorado State University Catalog > Courses
CS 165 CS2--Data Structures Credits: 4 (3-2-0)
Course Description: Object oriented concepts, ... Prerequisite: CS 162 with a minimum grade of C or ...
```

The chunk's content hash is the SHA-256 of that text. The same hash means the same embedding,
so unchanged chunks are not embedded again ([indexing.md](indexing.md)).

## The two settings

| Setting | Size limit | Overlap | CSU courses |
|---|---|---|---|
| `small` | 300 tokens | none | one per chunk |
| `large` | 800 tokens | 1 unit | packed, several per chunk |

`small` gives precise hits with little context around them. `large` gives fewer, fuller
chunks: more context per hit, but more unrelated text in each one. M7 compares them on the
30 evaluation questions (A3).

Sizes on the crawled pages (tokens estimated at 4 characters each; from
`ChunkerRealDataTests`, which also checks that no text is lost and no table row is cut):

| Site | Pages | `small` chunks | median / p95 tokens | `large` chunks | median / p95 tokens |
|---|---|---|---|---|---|
| CSU (7,729 courses) | 144 | 7,787 | 99 / 187 | 1,368 | 740 / 793 |
| Toronto | 475 | 1,103 | 206 / 284 | 677 | 196 / 782 |
| MIT OCW | 200 | 482 | 252 / 297 | 210 | 494 / 777 |
| Test site | 624 | 624 | 86 / 88 | 624 | 86 / 88 |

## Result on the 30 questions (A3): `small` is the default

Retrieval only, free (`eval/results/small/`, `eval/results/large/`). Complete@5 means every
expected page is among the top 5 chunks.

| Category | Recall@5 `small` | Recall@5 `large` | Complete@5 `small` | Complete@5 `large` |
|---|---:|---:|---:|---:|
| single fact (10) | 100% | 90% | 100% | 90% |
| multi-source (6) | 100% | 100% | 17% | 17% |
| multi-hop (8) | 100% | 88% | 62% | 50% |
| listing (2) | 100% | 100% | 100% | 100% |
| **overall (26)** | **100%** | 92% | **69%** | 62% |

`large` loses three questions, always for the same reason. A large chunk packs many CSU courses,
or a whole page of Toronto's course search listing, into one text. That chunk matches almost any
course question a little, and it crowds out the course's own page:
- sf03: CSC110Y1's page is beaten by listing pages;
- mh01: five CSU chunks fill the top 5;
- mh05: STA314H1 is found, CSC311H1 is not.

`small` keeps one course per chunk, so the course's own record wins.

**Choice: `small`** for search, answers and graph evidence. `large` stays indexed for the
comparison. Graded answers were measured on `small` only ([local-model.md](local-model.md#results-on-the-30-questions)).

## Known limits

- **Fixed on 2026-12-21:** the CSU record pattern first required a 2–4 letter subject, so the
  283 courses of the one-letter subjects `E` (English), `D` (Dance) and `F` (Forest & Rangeland Stewardship) were not
  split into records. The pattern is now `^[A-Z]{1,4} \d{3}[A-Z0-9]{0,2} .*Credits?: `, and
  `POST /index/rebuild?site=csu-catalog&force=true` re-chunked the CSU pages. Unchanged chunks
  reused their cached embeddings.

- An MIT page starts with one long navigation paragraph ("Browse Course Material Course
  Info ...") that the Phase 1 content selector keeps. It becomes one noisy chunk per page.
- Token counts are an estimate. Every chunk is far below the embedding model's limit
  (8,192 tokens for nomic-embed-text).
