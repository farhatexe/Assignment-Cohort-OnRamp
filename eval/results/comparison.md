# RAG (small) vs GraphRAG

Runs: `eval/results/small` (2026-12-21T20:20:12+00:00, commit `931f69e`) and `eval/results/graph` (2026-12-21T20:39:05+00:00, commit `abbd470`). Retrieval only: no answers were graded.

| Category | Questions | Recall@5 RAG (small) | Recall@5 GraphRAG | Complete@5 RAG (small) | Complete@5 GraphRAG | Correct RAG (small) | Correct GraphRAG | Refusal rate RAG (small) | Refusal rate GraphRAG |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| single_fact | 10 | 100% | 100% | 100% | 100% | - | - | - | - |
| multi_source | 6 | 100% | 100% | 17% | 100% | - | - | - | - |
| multi_hop | 8 | 100% | 100% | 62% | 100% | - | - | - | - |
| listing | 2 | 100% | 100% | 100% | 100% | - | - | - | - |
| unanswerable | 4 | - | - | - | - | - | - | - | - |
| **overall** | 30 | 100% | 100% | 69% | 100% | - | - | - | - |

## Questions where they differ

| Question | Category | Recall@5 RAG (small) | Recall@5 GraphRAG | Complete@5 RAG (small) | Complete@5 GraphRAG | Verdict RAG (small) | Verdict GraphRAG |
|---|---|---:|---:|---:|---:|---|---|
| ms02 | multi_source | 1 | 1 | 0 | 1 | - | - |
| ms03 | multi_source | 1 | 1 | 0 | 1 | - | - |
| ms04 | multi_source | 1 | 1 | 0 | 1 | - | - |
| ms05 | multi_source | 1 | 1 | 0 | 1 | - | - |
| ms06 | multi_source | 1 | 1 | 0 | 1 | - | - |
| mh01 | multi_hop | 1 | 1 | 0 | 1 | - | - |
| mh02 | multi_hop | 1 | 1 | 0 | 1 | - | - |
| mh03 | multi_hop | 1 | 1 | 0 | 1 | - | - |
