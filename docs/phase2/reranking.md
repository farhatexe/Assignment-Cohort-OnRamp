# Re-ranking (bonus A+, M15)

Hybrid search (M5) fuses two lists, keyword and vector. Neither reads the question and a chunk
**together**: keyword search counts shared words, and vector search compares two embeddings made
separately. A **cross-encoder** reads the question and the chunk as one input and scores how well
the chunk answers it. It judges relevance better, but it is too slow to run over every chunk, so
it only re-orders the few candidates hybrid search already found.

## Design

| Piece | What it does |
|---|---|
| `IRerankModel` (`Scraper.Core.Ai`) | The third model behind the one interface: `models.Reranker`, beside `models.Chat(role)` and `models.Embedding` |
| `TeiRerankModel` | `POST /rerank` on Text Embeddings Inference, the same server as the embeddings, with `BAAI/bge-reranker-base` |
| `FakeRerankModel` | Word overlap, for tests. It is not a model and measures nothing |
| `HybridSearch` | With `rerank`: the 20 best fused candidates (at least the limit) are scored against the question (title and chunk text), and the best are kept. `rerankScore` is returned beside the fused ranks |
| Fallback | No re-ranker configured, or it fails: the fused order is kept and a warning is returned, as when vector search is down |

The model is chosen by configuration, as the spec asks for every model:

```
Ai__Rerank__Provider = None (default) | Tei | Fake
Ai__Rerank__Model    = BAAI/bge-reranker-base
Ai__Rerank__Url      = http://reranker:80
```

It is used like this:
- `GET /search/hybrid?q=...&rerank=true`
- `POST /ask {"question": "...", "rerank": true}` (mode rag)
- `python eval/run_eval.py run --setting small --retrieval-only --rerank`, which writes
  `eval/results/small-rerank/`

**Cost.** None per call. The model runs locally on CPU, like the embeddings, and no text leaves the
machine. Calls are logged in `ModelCalls` with the role `Rerank`.

## How to run it

The re-ranker is a separate container under the compose profile `rerank`, so nothing is downloaded
unless asked:

```
docker compose --profile rerank up -d reranker        # first start downloads the model, about 1.1 GB
AI_RERANK_PROVIDER=Tei docker compose up -d api
python eval/run_eval.py run --setting small --retrieval-only --rerank
python eval/run_eval.py compare eval/results/small eval/results/small-rerank --out eval/results/comparison-rerank.md
```

## Effect on the metrics

Measured on 2026-12-22 with `bge-reranker-base`, on the 30 questions, retrieval only. Each cell is
Recall@5 / Complete@5 (one expected page in the top 5 / every expected page).

| Category | `small` | `small`, re-ranked | `large` | `large`, re-ranked |
|---|---:|---:|---:|---:|
| single fact (10) | 100% / 100% | 100% / 100% | 90% / 90% | 100% / 100% |
| multi-source (6) | 100% / 17% | 100% / **50%** | 100% / 17% | 100% / **50%** |
| multi-hop (8) | 100% / 62% | 100% / **75%** | 88% / 50% | 100% / **75%** |
| listing (2) | 100% / 100% | 100% / 100% | 100% / 100% | 100% / 100% |
| **overall** | 100% / 69% | 100% / **81%** | 92% / 62% | 100% / **81%** |

Per question: [small](../../eval/results/comparison-rerank.md),
[large](../../eval/results/comparison-rerank-large.md). The runs without re-ranking were repeated on
the same code and gave the same top 5 for every question, so the difference is the re-ranker's.

**It helps.**
- **Small chunks:** three questions become complete (ms02, ms06, mh03), and none gets worse.
- **Large chunks:** six questions become complete (sf03, ms02, ms03, ms06, mh03, mh05) and one is
  lost (ms01). The two that found no expected page (sf03, mh01) now find one.
- With re-ranking, the two chunk settings score the same. It repairs most of what large chunks lose.

**It does not reach GraphRAG**, which has every expected page for all 26 answerable questions
([rag-vs-graphrag.md](rag-vs-graphrag.md)); that ranking was tuned on some of these questions, and
the re-ranker was not. Five questions stay incomplete on small chunks:

| Question | What fills the top 5 |
|---|---|
| ms03, ms04, ms05 | Chunks of Colorado State pages; the second university's page is missing |
| mh01 | The course that answers is first, but the course the question starts from is missing |
| mh02 | Toronto search-listing pages; the prerequisite's own page is missing |

The cause is the same each time. A re-ranker scores each chunk **on its own**, so it cannot know
that the top 5 already covers one course and still needs the other. ms01 on large chunks shows it
going wrong: five Toronto linear algebra pages pushed out the MIT page. The graph starts from every
course the question names, so it does not have this problem.

**Word overlap is not enough.** The fake re-ranker, which scores a chunk by the share of the
question's words it holds, made retrieval worse (Complete@5 69% → 62%). The gain comes from the
model.

## Speed, and why it is off by default

| Per question, 20 candidates, laptop CPU, whole stack running | Median | Range |
|---|---:|---:|
| `small` | 23 s | 13–36 s |
| `large` | 21 s | 14–41 s |

The container also holds about 4.3 GB of memory. That is too slow for someone waiting on the Ask
page, so re-ranking stays **off by default** and is chosen per request. A GPU, or fewer
candidates, would be the way to use it live; neither was tried.

Two problems showed up only with the real server, and both are fixed:
- It accepts at most 32 texts per request, and `/ask` can send up to 60. They now go in batches
  (`Ai__Rerank__BatchSize`).
- The 30-second timeout was too short: some questions took longer. It is now 2 minutes.

**Limit.** 30 questions is a small set: one multi-source question is 17 points, and one multi-hop
question is 12.
