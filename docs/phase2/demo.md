# Demo script, Phase 2 (10 minutes, R8)

The video must show:
- single-fact, multi-source and multi-hop questions with citations;
- a refusal;
- a changed page updating the answer;
- the graph view;
- the evaluation results.

Phase 1's video ([../demo.md](../demo.md)) covers the crawler, so this one starts from crawled and
indexed data.

## Before recording (not part of the 10 minutes)

1. **Claude API key and approval.** Answers call Claude Opus 5.5. The video asks about ten
   questions, under $1 (each call is logged in `ModelCalls`). The key goes in `.env` only:
   `ANTHROPIC_API_KEY=...`.
2. **The full extraction has run** (about $3, approved separately), so the graph has
   `REQUIRES` / `EXCLUDES` edges, not only structure and link edges.
3. Start the stack with the real model for answers:

   ```powershell
   docker compose up -d
   ```

4. Check that the data is ready: `GET /index/status` shows nothing left to index, and
   `GET /graph/status` shows a finished build.
5. Open these tabs:
   - http://localhost:8080/Ask (log in as admin);
   - http://localhost:8080/Graph;
   - [docs/phase2/architecture.md](architecture.md);
   - [docs/phase2/rag-vs-graphrag.md](rag-vs-graphrag.md);
   - a PowerShell terminal in the repository folder.
6. Make sure the test page still says `9:00 to 18:00`. If an earlier run changed it, set it back:

   ```powershell
   docker compose exec testsite sh -c "sed -i 's/9:00 to 19:00/9:00 to 18:00/' /app/pages/opening-hours.html"
   ```

   Then run one Incremental crawl of **testsite-pages**, so the stored version says 18:00.

## Timeline

| Time | Step | Shows |
|---|---|---|
| 0:00 | 1. What Phase 2 adds | Architecture and the question-to-answer sequence |
| 1:00 | 2. A single-fact question | Cited answer; a citation opens the exact source page |
| 2:00 | 3. A multi-source question, RAG then GraphRAG | Both universities cited |
| 3:30 | 4. A multi-hop question in graph mode | The chain, the facts, the subgraph |
| 5:00 | 5. A question the pages cannot answer | Refusal |
| 5:45 | 6. Change a page, ask again | The answer follows the new version |
| 7:15 | 7. Graph view | Neighborhood, edge evidence, link edges |
| 8:15 | 8. Evaluation results | Per category, RAG vs GraphRAG, failures, cost |
| 9:15 | 9. Wrap up | Tests, docs, dump |

## 1. What Phase 2 adds (0:00 – 1:00)

Show the container diagram in [architecture.md](architecture.md) and point out:
- three queues: crawl, index, extract;
- the embeddings server;
- pgvector and the graph tables in the same PostgreSQL;
- Claude, called by the worker for extraction and once per question for the answer.

Then scroll to the sequence diagram: retrieval (rag or graph), one answer call, and the
citation check.

## 2. A single-fact question (1:00 – 2:00)

Ask page, mode **RAG**:

> What was the previous course number of CSC311H1 at the University of Toronto?

Expect *CSC411H1* with a citation [1]. Click [1]: it opens the Toronto course page. Point at the
quote under the source: it is copied from the page, and the API checked that it is there.

## 3. A multi-source question (2:00 – 3:30)

Ask in mode **RAG**:

> How many credits is Colorado State's CS 445 Introduction to Machine Learning, and what are the
> hours of the University of Toronto's CSC311H1 Introduction to Machine Learning?

The sources list shows mostly one site. Switch to **GraphRAG** and ask again: both courses are
seeds, and the answer cites the CSU catalog **and** the Toronto page. Say why: graph mode starts
from every course the question names. On the 30 questions, both expected pages were in the top 5
for 6 of 6 multi-source questions in graph mode, and 1 of 6 with RAG.

## 4. A multi-hop question (3:30 – 5:00)

Mode **GraphRAG**:

> Which probability distributions are covered by the St. George course that is the prerequisite
> of the University of Toronto's STA261H1?

Show:
- the seed STA261H1;
- the fact *STA261H1 REQUIRES STA257H1* (or *LINKS_TO*, if extraction has not run);
- the answer citing both pages: STA257H1 covers the binomial, geometric, Poisson and normal
  distributions;
- the small subgraph drawn under the answer.

## 5. A question the pages cannot answer (5:00 – 5:45)

> How much is the tuition fee for CSC311H1 at the University of Toronto?

Expect **"The sources do not say."** with no citations. The course page has no fees, and the
model is told to refuse rather than guess. A claim whose quote is not in its source is dropped
by the citation check.

## 6. A changed page updates the answer (5:45 – 7:15)

1. Ask in mode RAG, site **testsite-pages**:

   > What are the opening hours?

   Expect 9:00 to 18:00, cited.
2. Change the page:

   ```powershell
   docker compose exec testsite sh -c "sed -i 's/9:00 to 18:00/9:00 to 19:00/' /app/pages/opening-hours.html"
   ```

3. In the UI, start an **Incremental** crawl of testsite-pages. The changed page gets version 2.
   The new version queues an index job, which chunks and embeds it. The old version's chunks
   are no longer current.
4. Ask again: **9:00 to 19:00**, citing version 2 of the same URL.

## 7. Graph view (7:15 – 8:15)

Graph page, search `CSC311H1`, depth 1:
- the course with its department, breadth category, the course it replaced (CSC411H1), and the
  courses its page links;
- click an edge: its evidence, the page URL and the supporting text;
- click a node to walk on from it.

Mention the counts: about 8,400 nodes, 11,100 edges, 1,780 of them from Phase 1's link table.

## 8. Evaluation results (8:15 – 9:15)

Open [rag-vs-graphrag.md](rag-vs-graphrag.md):
- the per-category table;
- Complete@5 overall: 69% for RAG, 100% for GraphRAG after M15;
- the three failures examined, and what fixed them;
- the graded answers and the judge's agreement with the hand check, once the paid run is done;
- the total cost from `GET /ai/usage` (every model call, by role and model).

## 9. Wrap up (9:15 – 10:00)

- Tests: unit, integration (real PostgreSQL, pgvector and RabbitMQ) and web, all with fake
  models: the suite never calls a paid API.
- Docs: [checklist.md](checklist.md) maps every requirement to its module.
- The database dump ([database-dump.md](database-dump.md)) and the prompts
  (`src/Scraper.Infrastructure/Prompts/`).

## If something goes wrong

| Problem | Fix |
|---|---|
| An answer says *Fake answer* | The stack runs the free fake. Restart with the real model: `docker compose up -d api worker web` (no `AI_CHAT_PROVIDER=Fake`), with the key in `.env`. |
| The opening-hours answer still says 18:00 | The index job has not run yet. Check `GET /index/status`, then ask again. |
| The graph view says the drawing library did not load | The browser cannot reach the CDN (cdn.jsdelivr.net). Use another network; the edge table under the drawing still lists everything ([ui.md](ui.md)). |
| Graph mode finds no seed | Name the course by its code, for example "CSC311H1". |
