# RAG (small) vs GraphRAG

Runs: `eval/results/small-local` (2026-12-22T16:39:29+00:00, commit `e8a9b26`) and `eval/results/graph-local` (2026-12-22T17:35:16+00:00, commit `e8a9b26`).

| Category | Questions | Recall@5 RAG (small) | Recall@5 GraphRAG | Complete@5 RAG (small) | Complete@5 GraphRAG | Correct RAG (small) | Correct GraphRAG | Refusal rate RAG (small) | Refusal rate GraphRAG |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| single_fact | 10 | 100% | 100% | 100% | 100% | 100% | 100% | - | - |
| multi_source | 6 | 100% | 100% | 17% | 100% | 50% | 83% | - | - |
| multi_hop | 8 | 100% | 100% | 62% | 100% | 38% | 12% | - | - |
| listing | 2 | 100% | 100% | 100% | 100% | 100% | 0% | - | - |
| unanswerable | 4 | - | - | - | - | 100% | 100% | 100% | 100% |
| **overall** | 30 | 100% | 100% | 69% | 100% | 73% | 67% | 100% | 100% |

## Questions where they differ

| Question | Category | Recall@5 RAG (small) | Recall@5 GraphRAG | Complete@5 RAG (small) | Complete@5 GraphRAG | Verdict RAG (small) | Verdict GraphRAG |
|---|---|---:|---:|---:|---:|---|---|
| ms02 | multi_source | 1 | 1 | 0 | 1 | correct | correct |
| ms03 | multi_source | 1 | 1 | 0 | 1 | partially_correct | correct |
| ms04 | multi_source | 1 | 1 | 0 | 1 | incorrect | partially_correct |
| ms05 | multi_source | 1 | 1 | 0 | 1 | partially_correct | correct |
| ms06 | multi_source | 1 | 1 | 0 | 1 | correct | correct |
| mh01 | multi_hop | 1 | 1 | 0 | 1 | incorrect | incorrect |
| mh02 | multi_hop | 1 | 1 | 0 | 1 | incorrect | incorrect |
| mh03 | multi_hop | 1 | 1 | 0 | 1 | incorrect | incorrect |
| mh04 | multi_hop | 1 | 1 | 1 | 1 | correct | incorrect |
| mh06 | multi_hop | 1 | 1 | 1 | 1 | correct | incorrect |
| ls01 | listing | 1 | 1 | 1 | 1 | correct | partially_correct |
| ls02 | listing | 1 | 1 | 1 | 1 | correct | incorrect |
