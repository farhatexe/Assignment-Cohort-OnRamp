# Architecture, Phase 2 (R1)

Phase 2 adds retrieval and answers to the Phase 1 crawler, which is unchanged. The scope is
PostgreSQL only (decision D4). Phase 1's own diagrams are in [../architecture.md](../architecture.md).

## Containers

```mermaid
flowchart TB
    user([Browser user]) --> web[web<br/>Ask page, graph view]
    client([API client / Swagger]) --> api
    web -->|JWT| api[api<br/>/search/hybrid, /search/graph,<br/>/ask, /graph/*]

    subgraph queues [RabbitMQ]
        crawl[(crawl.jobs)]
        index[(index.jobs)]
        extract[(extract.jobs)]
    end

    api -->|start URLs| crawl
    api -->|re-index, re-extract| index & extract
    crawl --> w[worker ×N]
    index --> w
    extract --> w
    w -->|new page version| index
    w -->|indexed catalog page| extract

    w -->|chunks, vectors, facts,<br/>graph build every 60 s| db[(PostgreSQL 17 + pgvector<br/>Phase 1 tables, Chunks,<br/>ExtractedFacts, Graph*)]
    api -->|keyword + vector search,<br/>WITH RECURSIVE walk| db

    w -->|embed chunks| emb[embeddings<br/>TEI, nomic-embed-text]
    api -->|embed the question| emb
    api -.->|optional: rerank| rr[reranker<br/>TEI, bge-reranker-base<br/>profile 'rerank']
    w -->|extraction: Haiku 5.5| claude{{Claude API}}
    api -->|one answer call: Opus 5.5| claude
```

| Piece | Phase 2 role |
|---|---|
| `worker` | Three consumers in one process: crawl (Phase 1), index (chunk, embed, store), and extract (rules facts free, model facts paid). Also the graph build, every 60 s, when facts changed. All AI work is a queued job, never inside an API request. |
| `api` | Search and answers. The only model calls in a request are the question's embedding, the optional re-ranker, and one answer call. |
| `embeddings` | Text Embeddings Inference with `nomic-embed-text` v1.5 (768 values), on the CPU, no cost per call. |
| `reranker` | Optional (bonus A+). The same server with a cross-encoder; not started unless asked. |
| Claude API | Haiku 5.5 extracts relations; Opus 5.5 answers and judges (decision D1). Every call is logged in `ModelCalls` with its cost. |
| PostgreSQL | One database for everything: chunks with their vectors (pgvector, HNSW), facts with provenance, the graph tables. |

## From a page to the graph

```mermaid
flowchart TD
    V[Crawl stores a new page version] --> IJ[index job]
    IJ --> CH[Chunk: small 300 and large 800 tokens<br/>heading path, URL, version on each]
    CH --> EM{Embedding cached<br/>for this text hash?}
    EM -- yes --> ST[Store chunks + vectors;<br/>old version's chunks not current]
    EM -- no --> TEI[TEI embeds] --> ST
    ST --> RL[Re-link fact provenance<br/>to the new chunks]
    RL --> XJ[extract job, catalog pages only]
    XJ --> RU[Rules facts from the page structure<br/>courses, departments, breadth: free]
    XJ --> LLM[Model facts from requirement text<br/>REQUIRES, EXCLUDES, COVERS: Haiku]
    LLM --> VA{Valid? ontology, code pattern,<br/>span is in the chunk}
    VA -- no --> REJ[Rejected, logged with the reason]
    VA -- yes --> FA[(ExtractedFacts<br/>+ chunk, span, page, version)]
    RU --> FA
    FA --> GB[Graph build: entity resolution,<br/>+ link edges from Phase 1 links]
    GB --> GT[(GraphNodes, GraphEdges,<br/>GraphEvidence, GraphAliases)]
```

A new page version retires the old version's facts. The next graph build then drops their
evidence, and any edge no page supports any more ([graph.md](graph.md#updates)).

## From a question to a cited answer

```mermaid
sequenceDiagram
    autonumber
    actor U as User
    participant W as web (Ask page)
    participant A as api /ask
    participant E as embeddings (TEI)
    participant DB as PostgreSQL
    participant C as Claude Opus 5.5

    U->>W: question, mode rag or graph
    W->>A: POST /ask (JWT)
    alt mode rag
        A->>E: embed the question
        E-->>A: 768 values
        A->>DB: keyword search (tsvector) + vector search (HNSW)
        DB-->>A: two ranked lists
        A->>A: reciprocal rank fusion:<br/>top 8 chunks, at most 3 from one page
    else mode graph
        A->>DB: question's names → aliases → seed nodes
        A->>DB: WITH RECURSIVE walk, 2 hops<br/>(course relations, link edges)
        DB-->>A: subgraph + evidence chunk ids
        A->>DB: seeds' and reached courses' own chunks
        A->>A: facts in words + numbered chunks
    end
    A->>C: system rules + numbered sources (+ facts)
    C-->>A: JSON claims, each citing source numbers and a quote
    A->>A: citation check: every quote is in its cited chunk,<br/>else the claim is dropped (no claims: refusal)
    A-->>W: answer, citations (URL, snippet), subgraph
    W-->>U: answer with [1] [2] links to the source pages
```

Retrieval in graph mode is the same as `GET /search/graph`, which returns it without the answer
call; the free evaluation measures that. The answer and the citation check are the same in both
modes ([answers.md](answers.md), [graph-retrieval.md](graph-retrieval.md)).
