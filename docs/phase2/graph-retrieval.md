# GraphRAG: answering from the graph (Phase 2, M12)

`POST /ask` with `"mode": "graph"` answers from the knowledge graph. Mode `rag` (hybrid search,
[M6](answers.md)) is the baseline it is compared with. Both modes use the same answer model,
the same system prompt and the same citation check, so they differ only in what the model is
shown. Code: `GraphRetriever` (`src/Scraper.Infrastructure/Retrieval`), `AnswerService`.

## Steps

1. **Find the question's entities.** Every run of 1 to 6 words of the question is looked up
   among the node aliases (`GraphAliases`):
   - Codes in any written form: `CS 445`, `CS445`, `CSC311H1`, `CSC311` (Toronto codes without
     their suffix), `6.033` (every run of the MIT course).
   - Course titles, department names, topics of the closed list.
   - Institution names (`Toronto`, `MIT`, `CSU`): these limit the other matches to that institution.

   Longer matches win over the words inside them ("data structures" in a title, not the word
   "data"). Common words never match alone. A name with many nodes (a title like "Calculus")
   keeps the four best.

   **If the question names nothing in the graph,** hybrid search finds pages and the course
   records in those chunks become the start. A warning says so.
2. **Walk at least two hops** from each start node (`WITH RECURSIVE`, [graph.md](graph.md)):
   - two hops over the course relations (`REQUIRES`, `EXCLUDES`, `CROSS_LISTED_AS`, `REPLACES`,
     `COVERS`), so a prerequisite of a prerequisite is reached;
   - one hop over every relation (the department, the breadth category).
3. **Build the prompt.**
   - **Facts:** up to 40, the nearest to the start nodes first. Each is written out in words, for
     example "CS 445 Introduction to Machine Learning REQUIRES CS 165 CS2--Data Structures
     (prerequisite; option group 1 …; minimum grade C)", with the numbers of the sources that
     state it.
   - **Chunks:** the start nodes' own records first, then the rest of the page of each course the
     question names (at most 3 chunks a page), then the evidence chunks of the facts, up to `topK`.
     These are the numbered sources.
   - **Prompt:** [answer.graph.user.md](../../src/Scraper.Infrastructure/Prompts/answer.graph.user.md).
     The model may use the facts to connect sources, but a citation always quotes a source.
4. **Check and return.** Citations are checked as in `rag` mode (a quote must be in its chunk).
   The answer also returns `graph`:
   - `seeds`: the entities found, and how;
   - `facts`: what the model was shown, with source numbers;
   - `nodes` and `edges`: the subgraph used, each edge with its source URLs.

## Examples (live graph, structural facts only)

| Question | Start | What the walk finds |
|---|---|---|
| Which course replaced CSC411H1 at Toronto? | `uoft:CSC411H1` (code) | `CSC311H1 REPLACES CSC411H1` |
| Which MIT courses cover linear algebra? | `mit:18.06:spring-2010` (title), topic `linear algebra` | 40 `COVERS` facts, scoped to MIT |
| What courses deal with protein folding? | none named: BCH340H1, BC 512, BCH210H1 from search | their departments and breadth categories |

The prerequisite, exclusion and topic edges of CSU and Toronto come from the model's extraction
(M9), which was not run because it is paid. For those courses the walk finds structural facts and
Phase 1's links ([link-edges.md](link-edges.md)).

## Limits

- **Codes:** a question must name a course in one of its written forms. Misspelled codes are not
  guessed.
- **Long course pages:** all chunks are shown only for a course the question names. A course the walk
  reaches is shown with its record's chunk only.
- **Topics:** only names of the closed topic list match. Other subjects use the search fallback.
- **Settings:** graph mode always uses the `small` chunks, because the graph's evidence points
  at them.
- **Sites:** a site outside the graph (for example `books`) gets a refusal with a warning, and
  no model call.
