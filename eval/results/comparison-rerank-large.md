# RAG (large) vs RAG (large, re-ranked)

Runs: `eval/results/large` (2026-12-21T20:20:20+00:00, commit `931f69e`) and `eval/results/large-rerank` (2026-12-22T07:51:50+00:00, commit `379c62f`). Retrieval only: no answers were graded.

| Category | Questions | Recall@5 RAG (large) | Recall@5 RAG (large, re-ranked) | Complete@5 RAG (large) | Complete@5 RAG (large, re-ranked) | Correct RAG (large) | Correct RAG (large, re-ranked) | Refusal rate RAG (large) | Refusal rate RAG (large, re-ranked) |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| single_fact | 10 | 90% | 100% | 90% | 100% | - | - | - | - |
| multi_source | 6 | 100% | 100% | 17% | 50% | - | - | - | - |
| multi_hop | 8 | 88% | 100% | 50% | 75% | - | - | - | - |
| listing | 2 | 100% | 100% | 100% | 100% | - | - | - | - |
| unanswerable | 4 | - | - | - | - | - | - | - | - |
| **overall** | 30 | 92% | 100% | 62% | 81% | - | - | - | - |

## Questions where they differ

| Question | Category | Recall@5 RAG (large) | Recall@5 RAG (large, re-ranked) | Complete@5 RAG (large) | Complete@5 RAG (large, re-ranked) | Verdict RAG (large) | Verdict RAG (large, re-ranked) |
|---|---|---:|---:|---:|---:|---|---|
| sf03 | single_fact | 0 | 1 | 0 | 1 | - | - |
| ms01 | multi_source | 1 | 1 | 1 | 0 | - | - |
| ms02 | multi_source | 1 | 1 | 0 | 1 | - | - |
| ms03 | multi_source | 1 | 1 | 0 | 1 | - | - |
| ms06 | multi_source | 1 | 1 | 0 | 1 | - | - |
| mh01 | multi_hop | 0 | 1 | 0 | 0 | - | - |
| mh03 | multi_hop | 1 | 1 | 0 | 1 | - | - |
| mh05 | multi_hop | 1 | 1 | 0 | 1 | - | - |
