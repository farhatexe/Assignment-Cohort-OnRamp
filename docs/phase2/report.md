# Phase 2 report: RAG and GraphRAG over the crawled catalogs

**Track 1, GraphRAG**, with hybrid RAG as the baseline. The corpus is Phase 1's crawl of three
university course catalogs:

| Site | Pages | Courses |
|---|---:|---:|
| Colorado State | 144 | 7,729 |
| Toronto Arts & Science | 475 | 443 |
| MIT OpenCourseWare | 200 | 118 |

Every requirement is mapped to its module and status in [checklist.md](checklist.md).

**Status (2026-12-22): complete as built, at a cost of $0.** Every feature is implemented and
tested. By decision, no paid model call was made, so some results were never measured. They are
listed here and never given a number below:

| Not measured | Why | What we have instead |
|---|---|---|
| Answers written by Claude and graded by the paid judge | About 60 answers and a judge (about $6) | All 30 questions answered in both modes by a free local model, graded by Claude Code (section 5) |
| Relations read by the model: `REQUIRES`, `EXCLUDES`, topics | 7,883 calls (about $3 with Claude) | A graph of the facts read by rules, plus Phase 1's links |
| Haiku against Opus on 50 records (decision D1) | About $1 | The comparison endpoint is built and tested |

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
| Chat, free option | Qwen3.5 4B on llama.cpp (CPU), off by default | Ollama | No key and no cost; weaker, and about 2 minutes per answer ([local-model.md](local-model.md)) |
| Embeddings | nomic-embed-text v1.5 on TEI (CPU) | Ollama; a hosted embedding API | Free and local; 228 MB image against 3.3 GB |
| Vector store | pgvector in the same PostgreSQL | Qdrant | One database: chunks, keywords, vectors and graph join in SQL |
| Re-ranker (bonus) | bge-reranker-base on TEI, off by default | None (fused order) | Local and free per call |

Every model sits behind one interface (`IModels`: chat by role, embedding, re-ranker) and is
chosen by configuration. Tests use fake models only. Every call is logged with its tokens and cost
(`ModelCalls`, `GET /ai/usage`). A spending cap stops extraction at `Extraction__MaxCostUsd`.

**Total cost: $0.**
- About 1,900 embedding calls (2.4 M tokens) and 62 re-ranking calls ran locally.
- Extraction ran on the free fake model, and the 60 evaluation answers on the free local one.

Running everything with Claude would cost about $11 (an estimate). Details: [models.md](models.md),
[extraction.md](extraction.md#cost).

## 4. Ontology and the merge check (R4)

The ontology has **5 node types and 9 edge types** ([graph/ontology.md](../../graph/ontology.md)):
- node types: Institution, Department, Course, Topic, BreadthCategory;
- edge types: `REQUIRES`, `EXCLUDES`, `CROSS_LISTED_AS`, `REPLACES`, `COVERS`, `IN_DEPARTMENT`,
  `PART_OF`, `COUNTS_FOR`, and `LINKS_TO` (from M15).

The model reads only what the page's structure cannot give: requirement logic and topics.
Every fact keeps its page, version, chunk and supporting text. A fact whose text is not in its
chunk is rejected.

The live graph, built from structural facts only (the model extraction was not run), has:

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
- The merges that only the model's facts would add (other written forms of a course) are not in the sample.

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
- **Answer correctness** and **refusal rate:** measured with the free local model, not with Claude.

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
  model reads (`REQUIRES`, `EXCLUDES`), and the model extraction was not run.
- **The M15 fix:** Phase 1's links reach the course a requirement names, and a ranking prefers
  the reached course whose title shares the question's words.

**Caution:** that ranking was tuned while looking at these failures. Six new questions, run once,
give a smaller gain: 6 of 7 crawled pages found, against 5 for RAG.

**Graded answers.** The free local model (Qwen3.5 4B) answered all 30 questions in both modes.
Share of correct answers:

| Category | Questions | RAG | GraphRAG |
|---|---:|---:|---:|
| single fact | 10 | 100% | 100% |
| multi-source | 6 | 50% (+33% partly) | **83%** (+17% partly) |
| multi-hop | 8 | **38%** | 12% |
| listing | 2 | **100%** | 50% (+50% partly) |
| unanswerable (refused, as it should be) | 4 | 100% | 100% |
| **overall** | 30 | **73%** (+7% partly) | 70% (+7% partly) |

Claude Code graded them with the judge's rubric, with the mode names hidden in the first run. It is
not the paid judge. The author checked 10 GraphRAG answers by hand and agreed with **10 of 10** grades
(seeing the grades while checking).

**GraphRAG wins multi-source questions and does not win multi-hop.** Overall the modes differ by one
question, so neither is the winner.
- **RAG's failures come from search:** for 7 of its 8, a needed passage was not found.
- **GraphRAG's come mostly from the small model:** for 6 of its 9, every needed passage was there.
- **Complete@5 counts pages, not passages.** In the other 3, GraphRAG had the right page but not the
  passage. By passage, GraphRAG found everything for 23 of 26 questions and RAG for 19.
- Those 3 are Colorado State questions that need the `REQUIRES` relations of the model extraction.
- **One miss was fixed** (ls02): graph mode left out part of long course pages. GraphRAG went from
  67% to 70%, on a question we had already seen.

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
Details: [database-dump.md](database-dump.md).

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

- **Coverage.** Toronto pages name 708 courses; 443 were crawled (decision D5). A
  question about an uncrawled course has no page to cite.
- **No paid model runs.** The graph has no `REQUIRES` / `EXCLUDES` edges, and topics only for MIT.
- **A small answer model, and no paid judge.** The answers come from a free 4B model and Claude Code
  graded them. Claude would probably answer more multi-hop questions, but that was not measured.
- **Small samples.** Eight multi-hop questions, and the six new ones. The percentages move 12
  points per question.

## 11. Video (R8)

The video is recorded separately, following the script in [demo.md](demo.md). It covers:
- single-fact, multi-source and multi-hop questions with citations;
- a refusal;
- a changed page updating the answer;
- the graph view;
- the evaluation results.
