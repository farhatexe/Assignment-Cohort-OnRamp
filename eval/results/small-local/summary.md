# Evaluation: setting `small`

Run 2026-12-22T16:39:29+00:00 on commit `e8a9b26`. Answers: qwen3.5-4b. Graded by: Claude Code with the judge's rubric, mode hidden (not the paid judge).

| Category | Questions | Recall@5 | Complete@5 | Correct | Partly correct | Refusal rate | Errors | Vector degraded |
|---|---:|---:|---:|---:|---:|---:|---:|---:|
| single_fact | 10 | 100% | 100% | 100% | 0% | - | 0 | 0 |
| multi_source | 6 | 100% | 17% | 50% | 33% | - | 0 | 0 |
| multi_hop | 8 | 100% | 62% | 38% | 0% | - | 0 | 0 |
| listing | 2 | 100% | 100% | 100% | 0% | - | 0 | 0 |
| unanswerable | 4 | - | - | 100% | 0% | 100% | 0 | 0 |
| **overall** | 30 | 100% | 69% | 73% | 7% | 100% | 0 | 0 |

Recall@5: an expected page is among the top 5 chunks; Complete@5: every expected page is (what a multi-source or multi-hop answer needs). Both count answerable questions only; the refusal rate counts unanswerable ones. "Vector degraded": questions where hybrid search fell back to keyword-only (the embedding server was busy).
