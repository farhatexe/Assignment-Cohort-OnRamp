# Vector RAG vs GraphRAG

Both answer a question in the same three steps: **find evidence → give it to the LLM → answer
with citations**. They differ in how they find the evidence.

## How each one finds evidence

**Vector RAG (hybrid in our case).** Pages are cut into chunks; each chunk becomes a vector (a
list of numbers that captures its meaning). The question becomes a vector too, and the chunks
*closest* to it are returned. Our hybrid version also runs the Phase 1 keyword search and merges
both lists (reciprocal rank fusion).

```mermaid
flowchart LR
    Q[Question] --> E[Embed] --> V[(Chunks + vectors)]
    Q --> K[(Keyword index)]
    V --> F[Merge: top chunks]
    K --> F
    F --> L[LLM answers from these chunks] --> A[Answer + citations]
```

**GraphRAG.** Before any question, an LLM reads every chunk and writes down the **facts** in it
as nodes and edges of a fixed ontology: *CSC311H1 –REQUIRES→ CSC207H1*. Each fact keeps the chunk
and URL it came from. For a question, we find the entities it names, **follow edges** for two or
more hops, and give the LLM the facts plus the chunks behind them.

```mermaid
flowchart LR
    Q[Question] --> N[Find entities:<br/>CSC311H1]
    N --> T[Follow edges 2+ hops<br/>WITH RECURSIVE]
    T --> G[(Nodes, edges,<br/>evidence)]
    G --> L[LLM answers from facts<br/>+ their chunks] --> A[Answer + citations<br/>+ subgraph used]
```

## Side by side

| | Vector RAG (hybrid) | GraphRAG |
|---|---|---|
| Finds evidence by | Similarity of text to the question | Following relationships between entities |
| Built from | Chunks + embeddings (cheap, no LLM) | LLM extraction of every chunk (costs tokens, takes hours) |
| Good at | Single facts, descriptions, fuzzy wording ("courses about neural networks") | **Chains** (A requires B requires C), **complete lists**, exact relationships |
| Weak at | Facts spread over pages that never mention each other; lists longer than the top-k results | Anything outside the ontology; depends on extraction quality |
| Wrong answers come from | The right chunk not being in the top results | A missed or wrong extraction, or a bad merge of two entities |
| Citations | The retrieved chunks | The evidence of each fact used (chunk, URL, quoted text) |
| Explainability | "These 5 passages looked relevant" | "These edges were followed" (the API returns the subgraph) |
| When a page changes | Re-embed that page | Re-extract that page; drop facts no page supports any more |
| Setup effort | Low | High: ontology, validation, entity resolution |

## On our data

### Where vector RAG is enough

*"How many credits is CS 345 at Colorado State?"* One chunk holds the answer. Both modes get it;
vector RAG does it without any graph.

*"Which MIT OpenCourseWare courses are about machine learning?"* A descriptive, fuzzy question.
Similarity search is good at this; the graph helps only through Topic nodes.

### Where GraphRAG wins

*"What must I complete before CSC311H1 (Introduction to Machine Learning) at Toronto, and what
do those courses require?"*

```text
CSC311H1 –REQUIRES→ CSC207H1 –REQUIRES→ CSC148H1   (each on its own page)
```

Vector search finds the CSC311H1 page, which names CSC207H1. But the CSC207H1 page never
mentions CSC311H1, so it does not look like the question and is not retrieved, and CSC148H1 is
not named on the CSC311H1 page at all: vector RAG stops one level deep. The graph follows the
edge to the second level. Our Toronto data has **1,055** two-hop chains like this (the second
level is not named on the first page), with every page crawled.

*"List all Toronto courses that require MAT237Y1."* The answer is on **30** pages, far more than
the top 5 chunks. The graph answers with one query over the REQUIRES edges.

At Colorado State, **2,054 prerequisite links point to another subject's page** (for example a
CS course that needs a MATH course). These need the same chain-following.

### Where it could be close

Colorado State lists a whole subject on one page, so a CS chain (CS 345 → CS 220 → CS 152) may
sit in nearby chunks of the same page. Vector RAG can sometimes find both. That is why the spec
asks us to **measure** both modes on the same 30 questions, and to explain the result if GraphRAG
does not win on multi-hop questions.

## Why we build both

1. The spec requires both: Part A (hybrid RAG) is for every track, and Track 1 is graded on the
   comparison.
2. GraphRAG uses vectors: to match "machine learning" in a question to a Topic node, and to fetch
   the chunks behind each fact.
3. Hybrid RAG is the fallback when a question is outside the ontology.

## What we expect, and will measure

| Category | Expected winner | Why |
|---|---|---|
| Single fact (10) | Tie | One chunk holds the answer |
| Multi-source (6) | Tie, or GraphRAG slightly | Both need two sites; Topic nodes connect them |
| Multi-hop (8) | **GraphRAG** | Follows chains across pages |
| Listing (2) | **GraphRAG** | Complete lists instead of the top 5 |
| Unanswerable (4) | Tie | Both refuse when no evidence is found |

These are expectations, not results. The real numbers (Recall@5, correctness, refusals) will come
from the evaluation runner and go into the report.
