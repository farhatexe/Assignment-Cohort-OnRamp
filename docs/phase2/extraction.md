# Graph extraction (Phase 2, M9)

Extraction turns the crawled catalog pages into **facts**: the nodes and edges of the graph in
[graph/ontology.md](../../graph/ontology.md), each with its supporting text. Entity resolution
(M10) and the graph tables (M11) are built from these facts.

It runs as queued jobs on the workers, like indexing, never inside an API request.

## How one page is extracted

```
extract.jobs ──> worker: GraphExtractor
                   1. read the page's course records   (blocks + selector fields, no model)
                   2. store the structural facts        ("rules": no model, no cost)
                   3. per record: ask the model ──> validate every item ──> store accepted facts
                                                                       └─> store rejected items + reasons
```

**One call per course record**, not per raw chunk. On CSU a record is exactly one small chunk
(one course). On Toronto it is one page: a label such as "Prerequisite" and its text can fall in
different chunks, so the page's labelled paragraphs are read from the stored blocks (checklist
G4). Every fact still points at the chunk that holds its supporting text.

| Catalog | Records | Model calls |
|---|---:|---:|
| CSU | 7,440 courses (7,729 record lines: 289 are listed twice on their page) | 7,440 |
| Toronto | 443 course pages | 443 |
| MIT OpenCourseWare | 118 course pages | 0: topics and departments are on the page (G5), and OCW lists no requirements |

## What comes from the page, and what from the model

| Fact | From |
|---|---|
| Course code, title, credits, hours, terms offered (CSU) | The record line `CS 445 Introduction to Machine Learning Credits: 4 (3-2-0)` and its `Term Offered:` part |
| Course code, title, hours (Toronto) | The page title `CSC311H1: Introduction to Machine Learning` and the `Hours` paragraph |
| Course number, term, level (MIT) | The `courseNumber` selector field `18.06 \| Spring 2010 \| Undergraduate` |
| Department and institution | CSU's `subject` selector field, Toronto's code prefix, MIT's "Departments" list |
| Toronto breadth category, previous number | The `Breadth Requirements` and `Previous Course Number` paragraphs |
| MIT topics, MIT earlier number | The page's "Topics" lists (split against the closed list); "(formerly 18.443)" |
| **REQUIRES** (with kind, group, minimum grade, concurrent), **EXCLUDES**, **CROSS_LISTED_AS**, **REPLACES** (CSU), **COVERS** (CSU, Toronto) | **The model**, reading the record text |

The model never chooses the source of an edge: it is always the record's own course. The model
only names targets, in five fixed lists (`requires`, `excludes`, `crossListed`, `replaces`,
`topics`), so it cannot invent a relation type. The prompts are
[`extract.system.md`](../../src/Scraper.Infrastructure/Prompts/extract.system.md) and
[`extract.user.md`](../../src/Scraper.Infrastructure/Prompts/extract.user.md).

## Validation

The answer must follow a JSON schema (structured output), and the server checks every item
again (`ExtractionValidator`). An item is **rejected** when:

- its list is not one of the five (no free-form relations);
- it has a property its type does not declare, or a value outside the allowed ones;
- its course code does not match the institution's pattern (`CSC207` without a campus suffix,
  `Data Structures`), or it points at the course itself;
- its topic is not on the closed list;
- its supporting text (`span`) is not in the record.

An answer that is not a JSON object is rejected whole (status `Invalid`). Rejected items are
logged by the worker and stored with their reasons, next to the model's raw answer, for audit.

## Storage and provenance

| Table | One row per |
|---|---|
| `GraphExtractions` | course record × model (or `rules`) × document version: status (`Accepted`, `Partial`, `Invalid`, `Refused`, `Rules`), counts, rejected items, raw answer |
| `ExtractedFacts` | accepted node or edge: type, from, to, properties, **supporting text, chunk, document version, URL**, source (`rules` or `model`) |

Rows are never updated. A new page version adds new rows and retires the old ones
(`IsCurrent = false`), like chunks.

## Cost

- **Cache:** the input (prompt version + record text) is hashed. An input extracted before is
  never sent again; its answer is re-checked and reused. Only changed records of a new version
  cost anything.
- **Cap:** extraction stops calling the model once extraction calls have cost
  `Extraction__MaxCostUsd` (default 5 USD) in total, from the usage log. Records not reached are
  picked up by a later `POST /graph/extract`.
- **Off by default:** `EXTRACTION_ENABLED=false` in `.env`. Without an API key (`AI_CHAT_PROVIDER=Fake`)
  the whole pipeline runs for free: rules facts are real, model answers are empty and stored
  as `fake:…`, so a real run never reuses them.

**The full run was not made** (no paid calls, by decision). Estimate for it with Claude Haiku 5.5 (about 1,150 input and up to 500 output tokens
a record, thinking included): 7,883 records × ~0.04 cents ≈ **3 USD**.

## The 50-record test (decision D1)

Built and tested, **not run** (paid). Before a full run, both models extract the same fixed sample: 40 CSU records with prerequisite
logic and 10 Toronto records with requirements (the same records every time).

```http
POST /graph/extract?sample=50&model=claude-haiku-5-5
POST /graph/extract?sample=50&model=claude-opus-5-5
GET  /graph/extract/compare?a=claude-haiku-5-5&b=claude-opus-5-5
```

`compare` reports, per record and in total, the relations both models found, the ones only one
found, invalid answers, rejected items and cost. If Haiku is clearly worse, extraction switches
to Opus (D1). Estimated cost: about 0.02 USD for Haiku, about 1 USD for Opus.

## Endpoints

| Endpoint | Role | What |
|---|---|---|
| `POST /graph/extract?site=&model=&sample=` | admin | Queue extraction for every indexed catalog page, or for a fixed sample of records |
| `GET /graph/extract/status` | admin | Records per site, model and status; facts stored; cost so far against the cap; queue |
| `GET /graph/extractions?course=&model=&status=&site=&limit=` | viewer | Current extractions with facts, provenance and rejected items |
| `GET /graph/extract/compare?a=&b=` | admin | Two models on the records both extracted |

A newly indexed version of a catalog page queues its extract job automatically when extraction is on.

## Known limits

- An AND inside an OR ("A or (B and C)") is flattened into one group (see the ontology).
- CSU writes corequisites inside "Prerequisite: … may be taken concurrently"; they are
  `prerequisite` edges with `concurrent: true`, not `corequisite`.
