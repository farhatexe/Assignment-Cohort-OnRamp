# Phase 2 report: RAG and GraphRAG over the crawled catalogs

**Track 1, GraphRAG**, with hybrid RAG as the baseline. The corpus is Phase 1's crawl of three
university course catalogs:

| Site | Pages | Courses |
|---|---:|---:|
| Colorado State | 144 | 7,729 |
| Toronto Arts & Science | 475 | 443 |
| MIT OpenCourseWare | 200 | 118 |

Every requirement is mapped to its module and status in [checklist.md](checklist.md).

**Where it stands (2026-12-22).** Everything is built and tested, and $0 has been spent. Four
steps call Claude and wait for an API key and approval:

| Paid step | Estimate |
|---|---:|
| The 50-record extraction test (Haiku vs Opus, D1) | about $1 |
| The full extraction | about $3 |
| The graded evaluation | about $6 |
| The video's answers | under $1 |

The numbers below are retrieval only, which costs nothing.

## 1. Architecture (R1)

Phase 2 adds two queued jobs to the crawler and two kinds of request to the API:
- **index:** chunk, embed, store;
- **extract:** structural facts free, relations from the model;
- **search and `/ask`:** hybrid or graph retrieval, one answer call, a citation check.

All AI work runs as queued jobs. Only the answer call, and the question's embedding, run inside a
request.

Diagrams are in [architecture.md](architecture.md):
- the containers;
- from a page to the graph;
- the sequence from a question to a cited answer.

## 2. Chunking (R2)

| Setting | Size | Overlap | CSU courses |
|---|---|---|---|
| `small` | 300 tokens | none | one per chunk |
| `large` | 800 tokens | one unit | several per chunk |

Chunks follow the page's structure:
- a course record is never split;
- table rows are kept whole;
- each chunk keeps its heading path, URL and version.

| Setting | Recall@5 | Complete@5 |
|---|---:|---:|
| `small` | **100%** | **69%** |
| `large` | 92% | 62% |

On the 30 evaluation questions, a large chunk that packs many courses, or a whole search-listing
page, crowds out the course's own page. **`small` is the default.**
Details: [chunking.md](chunking.md).

## 3. Models, alternatives, cost (R3)

| Role | Model | Alternative considered | Why this one |
|---|---|---|---|
| Extraction | Claude Haiku 5.5 | Claude Opus 5.5 (the 50-record test decides, D1); a local model | Narrow, schema-checked work on 7,883 records: the cheap model |
| Answers, judge | Claude Opus 5.5 | Haiku | Answers need the stronger model; refusal fallback on Opus |
| Embeddings | nomic-embed-text v1.5 on TEI (CPU) | Ollama; a hosted embedding API | Free and local; 228 MB image against 3.3 GB |
| Vector store | pgvector in the same PostgreSQL | Qdrant | One database: chunks, keywords, vectors and graph join in SQL |
| Re-ranker (bonus) | bge-reranker-base on TEI, off by default | None (fused order) | Local and free per call |

Every model sits behind one interface (`IModels`: chat by role, embedding, re-ranker) and is
chosen by configuration. Tests use fake models only. Every call is logged with its tokens and cost
(`ModelCalls`, `GET /ai/usage`). A spending cap stops extraction at `Extraction__MaxCostUsd`.

**Cost so far: $0.**
- About 1,900 embedding calls (2.4 M tokens) and 62 re-ranking calls ran locally.
- Extraction and answers ran on the free fake model.

The estimated total for the paid steps is about $11. Details: [models.md](models.md),
[extraction.md](extraction.md#cost).

## 4. Ontology and the merge check (R4)

The ontology has **5 node types and 9 edge types** ([graph/ontology.md](../../graph/ontology.md)):
- node types: Institution, Department, Course, Topic, BreadthCategory;
- edge types: `REQUIRES`, `EXCLUDES`, `CROSS_LISTED_AS`, `REPLACES`, `COVERS`, `IN_DEPARTMENT`,
  `PART_OF`, `COUNTS_FOR`, and `LINKS_TO` (from M15).

The model reads only what the page's structure cannot give: requirement logic and topics.
Every fact keeps its page, version, chunk and supporting text. A fact whose text is not in its
chunk is rejected.

The live graph, built from structural facts only (before the paid extraction), has:

| Nodes | Count |
|---|---:|
| Course | 8,072 (71 named but not crawled) |
| Department | 217 |
| Topic | 82 |
| BreadthCategory | 5 |
| Institution | 3 |

| Edges | Count |
|---|---:|
| `IN_DEPARTMENT` | 7,997 |
| `LINKS_TO` | 1,780 |
| `COVERS` | 624 |
| `COUNTS_FOR` | 404 |
| `PART_OF` | 217 |
| `REPLACES` | 80 |

**Entity resolution** joins facts by key, and records 77 merges with the rule that made each one.

**Merge check:** a fixed sample of 20 merges, checked against the pages.
- The first sample had **19 of 20** right. The wrong one joined four unrelated MIT resource pages
  under a placeholder department.
- After the fix, **20 of 20** were right.
- It will be repeated after the paid extraction, which adds the written-form merges.

Details: [entity-resolution.md](entity-resolution.md).

## 5. Evaluation (R5)

There are 30 questions with expected answers and URLs ([evaluation.md](evaluation.md)):

| Category | Questions |
|---|---:|
| Single fact | 10 |
| Multi-source | 6 |
| Multi-hop | 8 |
| Listing | 2 |
| Unanswerable | 4 |

Metrics:
- **Recall@5:** one expected page is in the top 5 chunks.
- **Complete@5:** every expected page is.
- Graded answers and the refusal rate come with the paid run.

Retrieval only:

| Category | RAG `small` | GraphRAG (M14) | GraphRAG (M15: links, ranking) |
|---|---:|---:|---:|
| single fact | 100% / 100% | 100% / 100% | 100% / 100% |
| multi-source | 100% / 17% | 100% / **100%** | 100% / **100%** |
| multi-hop | 100% / 62% | 100% / 62% | 100% / **100%** |
| listing | 100% / 100% | 100% / 100% | 100% / 100% |
| **overall** | 100% / 69% | 100% / 88% | 100% / **100%** |

(Recall@5 / Complete@5.)

**GraphRAG wins where the question names its entities.**
- **Multi-source:** hybrid search fills its top 5 with the stronger match, often five chunks of
  one CSU page. The graph starts from every course the question names.
- **Multi-hop:** GraphRAG did not win at first.
- **Three failures examined** (mh02, mh03, mh05), all multi-hop: each needed a relation only the
  model reads (`REQUIRES`, `EXCLUDES`), and the paid extraction has not run.
- **The M15 fix:** Phase 1's links reach the course a requirement names, and a ranking prefers
  the reached course whose title shares the question's words.

**Caution:** that ranking was tuned while looking at these failures. Six new questions, run once,
give a smaller gain: 6 of 7 crawled pages found, against 5 for RAG.

Details: [rag-vs-graphrag.md](rag-vs-graphrag.md), [link-edges.md](link-edges.md).

## 6. Prompts (R6)

The prompts are files in the repository, not strings in code:

| File | Used for |
|---|---|
| `src/Scraper.Infrastructure/Prompts/extract.system.md`, `extract.user.md` | Extraction: the ontology, the closed topic list, the JSON schema |
| `src/Scraper.Infrastructure/Prompts/answer.system.md` | Answer rules: cite every claim with a quote; refuse when the sources do not say |
| `src/Scraper.Infrastructure/Prompts/answer.user.md`, `answer.graph.user.md` | The question and numbered sources (plus the facts, in graph mode) |
| `eval/run_eval.py` (`JUDGE_SYSTEM`) | The judge: correct, partially correct or incorrect against the expected answer |

## 7. Database dump (R7)

`sh scripts/dump-db.sh` writes the whole database to one compressed file: 152 MB, in about 20
seconds. The password hashes are left out. A restore was tested and matched the live row counts.
The final dump is made after the paid runs. Details: [database-dump.md](database-dump.md).

## 8. Bonuses

- **Phase 1 links as graph edges (C+).** Done and measured: 1,780 `LINKS_TO` edges. With the
  M15 ranking, graph multi-hop Complete@5 is 75% without the edges and 100% with them
  ([link-edges.md](link-edges.md)).
- **Re-ranking (A+).** Done and measured: a local cross-encoder (`bge-reranker-base`) raises
  hybrid RAG's Complete@5 from 69% to **81%** on small chunks and from 62% to **81%** on large ones,
  where Recall@5 also goes from 92% to 100%. It still trails GraphRAG: it scores each chunk alone,
  so one page or university can fill the top 5. It takes about 23 seconds per question on a laptop
  CPU, so it is off by default ([reranking.md](reranking.md)).

## 9. Phase 1 gaps fixed

| Gap in Phase 1 | Fix |
|---|---|
| No pgvector in the PostgreSQL image | Our own image: `postgres:17-alpine` + pgvector |
| The dead-letter table only knew crawl jobs | Dead letters of any kind, with the job kept for retry |
| Nothing happened when a page changed | A new version queues an index job |
| Toronto and MIT fields (requirements, topics) only as text | Read from the stored blocks, without crawling again |

Details: [index-jobs.md](index-jobs.md), [extraction.md](extraction.md).

## 10. Limits

- **Coverage.** Toronto pages name 708 courses; 443 were crawled (decision D5, proposed). A
  question about an uncrawled course has no page to cite.
- **The paid steps.** Until they run, the graph has no `REQUIRES` / `EXCLUDES` / topic edges from
  the model, and the answers are not graded.
- **Small samples.** Eight multi-hop questions, and the six new ones. The percentages move 12
  points per question.

## 11. Video (R8)

The script is in [demo.md](demo.md). It covers:
- single-fact, multi-source and multi-hop questions with citations;
- a refusal;
- a changed page updating the answer;
- the graph view;
- the evaluation results.
