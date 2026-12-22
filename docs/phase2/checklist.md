# Phase 2 plan and checklist

Source: *Distributed Web Scraper — Phase 2: RAG and GraphRAG* (the spec).
Status legend: **Done** · **Not measured** (built and tested, but the run needs paid or very slow
model calls, and by decision none was made).

**Final status (2026-12-22):** every feature is done. Not measured: answer correctness (B5), the
refusal rate (B6) and the parts of C13 and R5 that depend on them. The video (R8) is recorded by
the author.

## 1. Track: GraphRAG (Track 1)

We take **Track 1 — GraphRAG** (up to 100 points). Track 2 (structured tables, no graph) is
capped at 85.

**GraphRAG does not replace vector RAG; it is built on top of it.** The spec requires both:

| Spec part | Who | What it needs | Points |
|---|---|---|---|
| A. RAG core | everyone | chunks, **embeddings, vector + keyword (hybrid) search**, cited answers | 25 |
| B. Evaluation | everyone | 30 questions, metrics per category | 15 |
| C. Track 1 | GraphRAG | ontology, extraction, graph, traversal, **comparison: hybrid RAG vs GraphRAG** | 30 |
| API and UI | everyone | `/search/hybrid`, `/ask` with `mode` = `rag` or `graph`, graph view | 10 |
| Report and video | everyone | | 15 |
| Engineering | everyone | model work as queued jobs, caching, cost | 5 |
| Bonus | | re-ranking (4), Phase 1 links as graph edges (4) | 8 |

GraphRAG also uses vectors itself: to match a question to graph nodes, and to fetch the chunks
behind each fact. So the plan is: **vector RAG first (the baseline), GraphRAG second (the main
mode), then measure both.** See [vector-vs-graph-rag.md](vector-vs-graph-rag.md).

Declared in the README on 2026-12-16 (the spec asked for it by the end of week 1).

## 2. What our data supports

Measured on the Phase 1 export (`samples/`, 819 documents):

| Site | What the pages hold | Useful for |
|---|---|---|
| A: Colorado State | 144 subject pages listing **about 6,000 courses**: code, title, credits, description, prerequisites with *and / or* groups and minimum grades | Prerequisite chains: 4,058 links on the same page, **2,054 to another subject's page** |
| B: MIT OCW | 118 course pages: number, term, level, departments, **topics**. No prerequisites. Instructor names were removed in Phase 1 (privacy) | Topics and departments; questions across universities |
| C: Toronto | 443 course pages (57 subjects): **prerequisites, corequisites, exclusions**, breadth requirements | Chains across pages: **1,055 two-hop chains** whose pages were all crawled and whose second level is not named on the first page (for example CSC311H1 → CSC207H1 → CSC148H1) |

Consequences:

- **No Instructor node type.** Our sites do not name instructors (or we removed them). The
  ontology uses Course, Subject/Department, Institution, Topic, Level and Requirement-style
  edges instead. Multi-hop questions follow prerequisite and exclusion chains.
- **Prerequisites are logic, not lists.** "(CS 220) and (CS 152 or CS 165)" needs an edge
  property for the *or* group, and one for minimum grade and "may be taken concurrently".
- **One CSU page holds dozens of courses**, so chunking must split per course.

## 3. Decisions

| # | Decision | Choice | Why | Status |
|---|---|---|---|---|
| D1 | LLM for extraction and answers | **Claude Haiku 5.5** for the bulk extraction, **Claude Opus 5.5** for answers and the judge. Before the full run, both extract the same 50 chunks (mostly CSU prerequisite logic); if Haiku is clearly worse, extraction switches to Opus (one setting) | Extraction is narrow, schema-checked work and runs on every chunk; answers need the stronger model. Alternative: a local model, free but slow on a laptop CPU; added later as an option ([local-model.md](local-model.md)) | Decided |
| D2 | Embedding model | **`nomic-embed-text` v1.5**, local, served by Hugging Face **Text Embeddings Inference** (CPU) | Free and local, each text embedded once (content-hash cache). TEI's image is 228 MB against Ollama's 3.3 GB. Alternative: a hosted embedding API ([models.md](models.md)) | Decided (M4) |
| D3 | Vector store | **pgvector** in the existing PostgreSQL | Chunks, keyword index, graph and vectors in one database: one transaction, SQL joins. Alternative: Qdrant (one more service to keep in sync) ([indexing.md](indexing.md)) | Decided (M4) |
| D4 | SQL Server | Phase 2 features **PostgreSQL only**; Phase 1 keeps running on both | The spec requires PostgreSQL, pgvector and `WITH RECURSIVE`. SQL Server 2022 has no vector type. On SQL Server the Phase 2 endpoints answer that the feature needs PostgreSQL | Decided |
| D5 | Toronto coverage | Keep the 443 pages | 1,055 complete two-hop chains are enough. A bigger crawl costs time at 1 request/second | In effect: every result uses these pages |

**Estimated indexing cost**, made before the build. The actual cost is **$0**, because no paid run was made:

| | Opus 5.5 everywhere | Haiku 5.5 for extraction, Opus 5.5 for answers |
|---|---|---|
| Extraction, about 7,000 chunks | about $35–70 (half with the Batch API) | about $1–3 |
| Embeddings (local) | $0 | $0 |
| Evaluation runs (about 150 answers and judgments) | about $10 | about $10 |
| **Total** | **about $45–80** | **about $11–15** |

Basis: 4.6 million characters of text (about 1.2 million tokens); Opus 5.5 at $4 / $20 per
million input / output tokens, Haiku 5.5 at $0.10 / $0.50; the ontology prompt cached. Caching
by content hash means a re-run of unchanged pages costs nothing.

## 4. Phase 1 gaps to fix first

| # | Gap | Fix | Status |
|---|---|---|---|
| G1 | The PostgreSQL image has no pgvector | Our image `docker/postgres`: `postgres:17-alpine` + pgvector 0.8.7. Not `pgvector/pgvector` (Debian): it sorts text differently, so the existing volume's indexes would need rebuilding | Done (M1) |
| G2 | The dead-letter table belongs to a crawl (`CrawlId`) | An index queue with the same retries and poison queue; `DeadLetters.Kind` (`Crawl` or `Index`) and the job kept as JSON for retry | Done (M1) |
| G3 | Nothing happens when a page gets a new version | Publish an `IndexJob` when a version is stored (`Indexing__Enabled`, on from M4) | Done (M1) |
| G4 | Toronto pages have no selector fields | Read the sections (prerequisite, corequisite, exclusion, breadth) from the stored blocks: each is a label block followed by its text. New CSS selectors would only apply after re-crawling the real sites | Done (M9: `CourseRecords` reads the labelled paragraphs) |
| G5 | OCW keeps topics and departments only as text | Same: read the `Departments` and `Topics` headings and their lists from the stored blocks | Done (M9) |

Details of G1–G3: [index-jobs.md](index-jobs.md).

Content is already stored as ordered blocks (headings, lists, tables), so the spec's "flat
string" gap does not apply.

## 5. Checklist

### Ground rules

| # | Requirement | Status |
|---|---|---|
| 1 | Track declared in the README | Done |
| 2 | All embedding and LLM work runs as queued jobs on the workers, never inside an API request | Done (embeddings M4, extraction M9, both on the workers). A request makes only the question's embedding, the optional re-ranking and the one answer call |
| 3 | Reuse Phase 1 retries, backoff and dead-letter queue for model jobs | Done (M1) |
| 4 | Model calls behind one interface (embedding, LLM, re-ranker), model chosen by configuration | Done (M2 embedding and LLM, [models.md](models.md); M15 re-ranker, [reranking.md](reranking.md)) |
| 5 | Model choice justified, one alternative each | Done ([report.md](report.md#3-models-alternatives-cost-r3)). The 50-record Haiku vs Opus test for D1 is built but was not run: it is paid |
| 6 | Cache by content hash: unchanged content is never embedded or extracted twice | Done (embeddings M4, extraction M9; tests `Unchanged_text_is_never_embedded_twice…` and `The_same_input_is_never_sent_twice…`) |
| 7 | Total indexing cost reported | Done (every call logged with its cost, `GET /ai/usage`, M2). Indexing cost **$0**: the embeddings run locally ([report.md](report.md#3-models-alternatives-cost-r3)) |
| 8 | Phase 1 gaps fixed and noted in the report (section 4) | Done (G1–G3 in M1, G4–G5 in M9; section 4 above and [report.md](report.md#9-phase-1-gaps-fixed)) |

### Part A — RAG core (25)

| # | Requirement | Status |
|---|---|---|
| A1 | Structure-aware chunking (headings, blocks; one CSU course per chunk); never split a table row | Done (M3, [chunking.md](chunking.md)) |
| A2 | Each chunk stores document ID, version, source URL, site, heading path, order, content hash | Done (M3, M4) |
| A3 | Two chunking settings compared on the Part B questions | Done for retrieval (M16: `small` 100% / 69% Complete@5, `large` 92% / 62%; [chunking.md](chunking.md#result-on-the-30-questions-a3-small-is-the-default)); graded answers not measured |
| A4 | Embeddings stored in pgvector; choice justified against one alternative | Done (M4, [indexing.md](indexing.md)) |
| A5 | New page version: only that page is re-chunked and re-embedded; old chunks stop being retrieved | Done (M4) |
| A6 | A failed re-index does not leave the page half indexed | Done (M4) |
| A7 | Hybrid retrieval: Phase 1 full-text search + vector search, reciprocal rank fusion, site filter | Done (M5, [hybrid-search.md](hybrid-search.md)) |
| A8 | Cited answers: the LLM answers only from retrieved chunks; each claim cites a URL and snippet | Done (M6, [answers.md](answers.md)); checked with a real local model ([local-model.md](local-model.md#trial-four-questions)), not with Claude |
| A9 | Citations to chunks that were not retrieved are removed | Done (M6) |
| A10 | "The sources do not say" when the answer is not there (refusal) | Done (M6) |
| A11 | Multi-source answers cite both sites | Done (M6, tested with a scripted model) |
| A+ | Bonus: re-ranking step and its effect on the metrics (4) | Done (M15): cross-encoder re-ranker, Complete@5 69% → 81% (`small`) and 62% → 81% (`large`), about 23 s per question on CPU, off by default ([reranking.md](reranking.md)) |

### Part B — Evaluation (15)

| # | Requirement | Status |
|---|---|---|
| B1 | `eval/questions.json`: 30 questions with expected answer and source URLs, each checked against the pages | Done (M7, [evaluation.md](evaluation.md); checked in CI) |
| B2 | Categories: 10 single fact, 6 multi-source, 8 multi-hop, 2 listing, 4 unanswerable | Done (M7) |
| B3 | Runner script calls the API for every question | Done (M7, `eval/run_eval.py`) |
| B4 | Recall@5 per category | Done: `small` 100%, `large` 92% ([small](../../eval/results/comparison.md), [large](../../eval/results/comparison-large.md), [report.md](report.md#5-evaluation-r5)) |
| B5 | Answer correctness per category (LLM judge; 10 answers hand-checked, agreement reported) | **Not measured.** The judge, the hand-check file and the agreement report are built and tested; the run costs about $4–5. Trial of four answers: 2 correct, 1 partly, 1 wrong ([local-model.md](local-model.md#trial-four-questions)) |
| B6 | Refusal rate on unanswerable questions | **Not measured** over the four questions (runs with B5). The refusal path is tested, and the local model refused un02 as it should |
| B7 | Raw results saved so the numbers can be reproduced | Done: `raw.jsonl` for every run in `eval/results/` |

### Part C — Track 1: GraphRAG (30)

| # | Requirement | Status |
|---|---|---|
| C1 | `graph/ontology.md` before coding: 4–8 node types, 5–10 edge types with allowed source/target, identity rules | Done (M8: 5 node types, 8 edge types, plus `LINKS_TO` in M15, [ontology.md](../../graph/ontology.md); checked in CI) |
| C2 | The LLM may only use the ontology's types; no free-form relations | Done (M9: five fixed lists in a JSON schema, checked again by `ExtractionValidator`; [extraction.md](extraction.md)) |
| C3 | Extraction per chunk as queued jobs; JSON validated; invalid output rejected and logged | Done (M9: `extract` queue; one call per course record, which is one chunk on CSU; rejected items logged and stored with reasons) |
| C4 | Selector fields reused instead of asking the LLM | Done (M9: codes, titles, credits, terms, departments, breadth, MIT topics come from the page) |
| C5 | Provenance for every node and edge: chunk, document version, source URL, supporting text | Done (M9: `ExtractedFacts`) |
| C6 | Entity resolution: normalized names, identity rules, aliases kept | Done (M10: `EntityResolver`, [entity-resolution.md](entity-resolution.md)) |
| C7 | 20 merges hand-checked; number correct reported | Done on the facts read by rules (M10: 19/20, the wrong one fixed, then 20/20) |
| C8 | Plain PostgreSQL tables: nodes, edges, aliases, evidence | Done (M11: [graph.md](graph.md)) |
| C9 | Traversal with `WITH RECURSIVE` | Done (M11: `GraphQueries`) |
| C10 | Updates: new version removes old evidence, re-extracts, deletes edges no page supports | Done (M11: the graph is rebuilt from current facts; tested) |
| C11 | Graph retrieval: find the question's entities, traverse at least 2 hops, give the LLM facts + their chunks | Done (M12: [graph-retrieval.md](graph-retrieval.md)) |
| C12 | Answers cite source URLs; the API returns the subgraph it used | Done (M12: `graph` in the answer) |
| C13 | Part B run in both modes (hybrid RAG, GraphRAG), compared per category; explain if GraphRAG does not win multi-hop | Done for retrieval, in both modes, explained ([rag-vs-graphrag.md](rag-vs-graphrag.md)); answer correctness **not measured** |
| C+ | Bonus: Phase 1 link table as extra edges, effect on retrieval (4) | Done (M15): 1,780 `LINKS_TO` edges; graph Complete@5 multi-hop 75% → 100%; six new questions checked ([link-edges.md](link-edges.md)) |

### API and UI (10)

| # | Requirement | Status |
|---|---|---|
| U1 | `GET /search/hybrid?q=` with scores | Done (M5) |
| U2 | `POST /ask` with `mode` = `rag` or `graph`: answer with citations (URL and snippet) | Done (`rag` M6, `graph` M12) |
| U3 | `GET /graph/nodes/{id}/neighbors?depth=` | Done (M11, with `types`, `direction`, evidence) |
| U4 | Same authentication as Phase 1; all endpoints in Swagger | Done (`/ask` and the ten `/graph` endpoints use the Phase 1 tokens and roles, and appear in Swagger) |
| U5 | Ask page: question box, answer with numbered citations that open the source page; RAG / GraphRAG toggle | Done (M13: [ui.md](ui.md)) |
| U6 | Graph view: search a node, see its neighborhood (Cytoscape.js); clicking an edge shows its source URLs | Done (M13; the drawing library ships with the app, and the drawing and edge clicks were checked in Chrome) |

### Report, video, deliverables (15)

| # | Requirement | Status |
|---|---|---|
| R1 | Updated architecture diagram; one sequence diagram from URL to cited answer | Done (M16: [architecture.md](architecture.md)) |
| R2 | Chunking choice and the comparison of two settings | Done for retrieval (M16: `small` chosen, [chunking.md](chunking.md), [report.md](report.md#2-chunking-r2)) |
| R3 | Models, one alternative each, total cost | Done (M16: [report.md](report.md#3-models-alternatives-cost-r3); total cost $0; about $11 estimated with Claude) |
| R4 | Ontology and merge-check results | Done (M16: [report.md](report.md#4-ontology-and-the-merge-check-r4); merge check on the facts read by rules) |
| R5 | Evaluation results per category; RAG vs GraphRAG; three failures examined | Done for retrieval, with three failures examined ([report.md](report.md#5-evaluation-r5)); answer results **not measured** |
| R6 | Prompt templates in the repository | Done (`src/Scraper.Infrastructure/Prompts/`, the judge in `eval/run_eval.py`; listed in [report.md](report.md#6-prompts-r6)) |
| R7 | Database dump | Done (M16: `scripts/dump-db.sh`, restore tested, [database-dump.md](database-dump.md)) |
| R8 | Video (≤ 10 min): single-fact, multi-source and multi-hop questions with citations, a refusal, a changed page updating the answer, the graph view, the evaluation results | Script ready ([demo.md](demo.md)); recorded by the author |

### Tests (from the agent prompt)

Chunking and table rows · chunk metadata · embedding interface and vector size · content-hash
cache · re-indexing and stale chunks · hybrid search and site filter · citation validation ·
refusals · multi-source answers · extraction JSON validation · ontology constraints · entity
resolution · evidence after updates · two-hop traversal · API authentication · evaluation
metrics. Fake model providers in tests: the test suite never calls a paid API.

## 6. Modules (one commit each, a pause after each)

| # | Module | Covers |
|---|---|---|
| M0 | Declare the track, record decisions D1–D5 | 1, 5 |
| M1 | Phase 1 gaps: pgvector image, AI jobs in the queues and dead-letter table, index job on new versions | G1–G3, 2, 3, 8 |
| M2 | Model interfaces + providers (Claude, Ollama, fake for tests), usage and cost log | 4, 7 |
| M3 | Chunking (two settings) | A1, A2 |
| M4 | Embedding jobs, pgvector, content-hash cache, re-indexing | 6, A4–A6 |
| M5 | Hybrid search endpoint | A7, U1 |
| M6 | Cited answers (`/ask`, mode `rag`), refusals, citation check | A8–A11, U2 |
| M7 | Evaluation questions + runner (measures the RAG baseline) | B1–B7, A3 |
| M8 | Ontology document | C1 |
| M9 | Extraction jobs with validation and provenance; section fields read from stored blocks; the 50-chunk Haiku vs Opus test | C2–C5, G4, G5, 5 |
| M10 | Entity resolution + merge check | C6, C7 |
| M11 | Graph tables, traversal, updates | C8–C10 |
| M12 | Graph retrieval (`/ask`, mode `graph`), neighbors endpoint | C11, C12, U3 |
| M13 | Ask page and graph view | U4–U6 |
| M14 | Evaluation in both modes, comparison, failure analysis | C13, R5 |
| M15 | Bonuses: re-ranking, link edges | A+, C+ |
| M16 | Report, diagrams, prompts, database dump, demo script | R1–R7 |
