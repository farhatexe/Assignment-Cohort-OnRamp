# RAG (small) vs RAG (small, re-ranked)

Runs: `eval/results/small` (2026-12-21T20:20:12+00:00, commit `931f69e`) and `eval/results/small-rerank` (2026-12-22T07:39:41+00:00, commit `379c62f`). Retrieval only: no answers were graded.

| Category | Questions | Recall@5 RAG (small) | Recall@5 RAG (small, re-ranked) | Complete@5 RAG (small) | Complete@5 RAG (small, re-ranked) | Correct RAG (small) | Correct RAG (small, re-ranked) | Refusal rate RAG (small) | Refusal rate RAG (small, re-ranked) |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| single_fact | 10 | 100% | 100% | 100% | 100% | - | - | - | - |
| multi_source | 6 | 100% | 100% | 17% | 50% | - | - | - | - |
| multi_hop | 8 | 100% | 100% | 62% | 75% | - | - | - | - |
| listing | 2 | 100% | 100% | 100% | 100% | - | - | - | - |
| unanswerable | 4 | - | - | - | - | - | - | - | - |
| **overall** | 30 | 100% | 100% | 69% | 81% | - | - | - | - |

## Questions where they differ

| Question | Category | Recall@5 RAG (small) | Recall@5 RAG (small, re-ranked) | Complete@5 RAG (small) | Complete@5 RAG (small, re-ranked) | Verdict RAG (small) | Verdict RAG (small, re-ranked) |
|---|---|---:|---:|---:|---:|---|---|
| ms02 | multi_source | 1 | 1 | 0 | 1 | - | - |
| ms06 | multi_source | 1 | 1 | 0 | 1 | - | - |
| mh03 | multi_hop | 1 | 1 | 0 | 1 | - | - |
