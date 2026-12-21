# RAG (large) vs GraphRAG

Runs: `eval/results/large` (2026-12-21T20:20:20+00:00, commit `931f69e`) and `eval/results/graph` (2026-12-21T20:39:05+00:00, commit `abbd470`). Retrieval only: no answers were graded.

| Category | Questions | Recall@5 RAG (large) | Recall@5 GraphRAG | Complete@5 RAG (large) | Complete@5 GraphRAG | Correct RAG (large) | Correct GraphRAG | Refusal rate RAG (large) | Refusal rate GraphRAG |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| single_fact | 10 | 90% | 100% | 90% | 100% | - | - | - | - |
| multi_source | 6 | 100% | 100% | 17% | 100% | - | - | - | - |
| multi_hop | 8 | 88% | 100% | 50% | 100% | - | - | - | - |
| listing | 2 | 100% | 100% | 100% | 100% | - | - | - | - |
| unanswerable | 4 | - | - | - | - | - | - | - | - |
| **overall** | 30 | 92% | 100% | 62% | 100% | - | - | - | - |

## Questions where they differ

| Question | Category | Recall@5 RAG (large) | Recall@5 GraphRAG | Complete@5 RAG (large) | Complete@5 GraphRAG | Verdict RAG (large) | Verdict GraphRAG |
|---|---|---:|---:|---:|---:|---|---|
| sf03 | single_fact | 0 | 1 | 0 | 1 | - | - |
| ms02 | multi_source | 1 | 1 | 0 | 1 | - | - |
| ms03 | multi_source | 1 | 1 | 0 | 1 | - | - |
| ms04 | multi_source | 1 | 1 | 0 | 1 | - | - |
| ms05 | multi_source | 1 | 1 | 0 | 1 | - | - |
| ms06 | multi_source | 1 | 1 | 0 | 1 | - | - |
| mh01 | multi_hop | 0 | 1 | 0 | 1 | - | - |
| mh02 | multi_hop | 1 | 1 | 0 | 1 | - | - |
| mh03 | multi_hop | 1 | 1 | 0 | 1 | - | - |
| mh05 | multi_hop | 1 | 1 | 0 | 1 | - | - |
