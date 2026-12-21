# Evaluation: GraphRAG (mode `graph`) (retrieval only)

Run 2026-12-21T20:39:05+00:00 on commit `abbd470`. Judge: not run, cost $0.00 (answer costs are in the ModelCalls table).

| Category | Questions | Recall@5 | Complete@5 | Correct | Partly correct | Refusal rate | Errors | Vector degraded |
|---|---:|---:|---:|---:|---:|---:|---:|---:|
| single_fact | 10 | 100% | 100% | - | - | - | 0 | 0 |
| multi_source | 6 | 100% | 100% | - | - | - | 0 | 0 |
| multi_hop | 8 | 100% | 100% | - | - | - | 0 | 0 |
| listing | 2 | 100% | 100% | - | - | - | 0 | 0 |
| unanswerable | 4 | - | - | - | - | - | 0 | 0 |
| **overall** | 30 | 100% | 100% | - | - | - | 0 | 0 |

Recall@5: an expected page is among the top 5 chunks; Complete@5: every expected page is (what a multi-source or multi-hop answer needs). Both count answerable questions only; the refusal rate counts unanswerable ones. "Vector degraded": questions where hybrid search fell back to keyword-only (the embedding server was busy).
