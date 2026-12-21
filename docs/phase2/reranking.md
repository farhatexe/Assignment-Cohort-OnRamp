# Re-ranking (bonus A+, M15)

Hybrid search (M5) fuses two lists, keyword and vector. Neither reads the question and a chunk
**together**: keyword search counts shared words, and vector search compares two embeddings made
separately. A **cross-encoder** reads the question and the chunk as one input and scores how well
the chunk answers it. It judges relevance better, but it is too slow to run over 30,000 chunks, so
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

**Not measured yet.** The model download (about 1.1 GB from huggingface.co) waits for approval,
and the disk had 4.5 GB free.

Two things are known already:

- **The wiring works end to end.** The live API with the fake re-ranker re-ordered every one of
  the 30 questions without an error.
- **Word overlap is not enough.** That fake, which scores a chunk by the share of the question's
  words it holds, made retrieval **worse**: Complete@5 fell from 69% to 62% overall, and
  multi-source fell from 17% to 0%. Hybrid search already counts words, so counting them again
  only pushes the chunks that repeat the question to the top. A real cross-encoder is the test.

What to look for when it runs:
- Complete@5 on multi-source questions (17% with RAG, 100% with GraphRAG). A re-ranker scores
  each chunk on its own, so it may not fix the "five chunks of one page" problem.
- Single-fact Recall@5 on the large chunks (90%).
