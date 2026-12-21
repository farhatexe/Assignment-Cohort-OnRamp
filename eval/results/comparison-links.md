# GraphRAG without links vs GraphRAG

Runs: `eval/results/graph-nolinks` (2026-12-21T20:39:06+00:00, commit `abbd470`) and `eval/results/graph` (2026-12-21T20:39:05+00:00, commit `abbd470`). Retrieval only: no answers were graded.

| Category | Questions | Recall@5 GraphRAG without links | Recall@5 GraphRAG | Complete@5 GraphRAG without links | Complete@5 GraphRAG | Correct GraphRAG without links | Correct GraphRAG | Refusal rate GraphRAG without links | Refusal rate GraphRAG |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| single_fact | 10 | 100% | 100% | 100% | 100% | - | - | - | - |
| multi_source | 6 | 100% | 100% | 100% | 100% | - | - | - | - |
| multi_hop | 8 | 100% | 100% | 75% | 100% | - | - | - | - |
| listing | 2 | 100% | 100% | 100% | 100% | - | - | - | - |
| unanswerable | 4 | - | - | - | - | - | - | - | - |
| **overall** | 30 | 100% | 100% | 92% | 100% | - | - | - | - |

## Questions where they differ

| Question | Category | Recall@5 GraphRAG without links | Recall@5 GraphRAG | Complete@5 GraphRAG without links | Complete@5 GraphRAG | Verdict GraphRAG without links | Verdict GraphRAG |
|---|---|---:|---:|---:|---:|---|---|
| mh02 | multi_hop | 1 | 1 | 0 | 1 | - | - |
| mh03 | multi_hop | 1 | 1 | 0 | 1 | - | - |
