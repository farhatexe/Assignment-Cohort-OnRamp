# RAG vs GraphRAG: results and failure analysis (Phase 2, M14)

The 30 questions of [evaluation.md](evaluation.md) were run through both modes:
- **RAG:** hybrid search, `GET /search/hybrid`, with the `small` and the `large` chunks;
- **GraphRAG:** graph retrieval, `GET /search/graph`, which is what `/ask` with `mode: graph` shows
  the answer model.

Each question is scored on the chunks the answer model would see.

**Scope.** The numbers below are about **retrieval only**. The graded answers and the model's facts
(requirements, exclusions, cross-listings, topics) need paid model runs, which were not made. So
this page compares what each mode finds, not how good its answers are.

## Measures

| Measure | Meaning |
|---|---|
| Recall@5 | **one** expected page is among the top 5 chunks |
| Complete@5 | **every** expected page is among the top 5 chunks. A multi-source or multi-hop answer needs all of them |
| Correct, refusal rate | from judged answers; **not measured** |

## Results (retrieval only)

Files: `eval/results/{small,large,graph}/`. The tables are
[comparison.md](../../eval/results/comparison.md) and
[comparison-large.md](../../eval/results/comparison-large.md).

GraphRAG is shown twice: as M14 left it, and with M15's link edges and ranking
([link-edges.md](link-edges.md)). The committed `eval/results/graph/` is the M15 run.

| Category | Questions | Recall@5 RAG small | Recall@5 RAG large | Recall@5 GraphRAG | Complete@5 RAG small | Complete@5 RAG large | Complete@5 GraphRAG (M14) | Complete@5 GraphRAG (M15) |
|---|---:|---:|---:|---:|---:|---:|---:|---:|
| single fact | 10 | 100% | 90% | 100% | 100% | 90% | 100% | 100% |
| multi-source | 6 | 100% | 100% | 100% | 17% | 17% | **100%** | **100%** |
| multi-hop | 8 | 100% | 88% | 100% | 62% | 50% | 62% | **100%** |
| listing | 2 | 100% | 100% | 100% | 100% | 100% | 100% | 100% |
| **overall** | 26 answerable | 100% | 92% | 100% | 69% | 62% | 88% | **100%** |

What the numbers say:

- **One page is easy for all.** All three find at least one right page for nearly every
  question, so Recall@5 does not separate them.
- **Multi-source questions** ask about two sites, for example CS 445 at CSU and CSC311H1 at
  Toronto. Hybrid search fills its top 5 with the stronger match, often five chunks of one CSU
  page, and finds both pages for only 1 of 6. The graph names both courses in the question and
  starts from both, so it finds both pages for all 6.
- **Multi-hop questions** were tied at 62% after M14. GraphRAG won mh01 (both pages, through
  `REPLACES` and the named courses) and lost mh05. The chains these questions follow
  (`REQUIRES`, `EXCLUDES`) come from the model's extraction, which was not run.
- **M15** gives GraphRAG those steps without the model: Toronto pages link the courses their
  requirements name ([link-edges.md](link-edges.md)). Multi-hop rises to 100%. On six new
  questions the gain is smaller: 6 of 7 crawled pages, against 5 for RAG.

## Three failures examined

All three are multi-hop questions where GraphRAG did not find the second page.

| Question | Needs | What GraphRAG did | Why | Fix |
|---|---|---|---|---|
| **mh02** Which distributions does the prerequisite of STA261H1 cover? | STA261H1 → its prerequisite STA257H1 | Started at STA261H1 and at STA347H1 (the word "probability" matched its title). Found no `REQUIRES` edge, so it stopped at their own pages | The `REQUIRES` edge STA261H1 → STA257H1 is a model fact, which was not extracted | The model extraction would add it, and the two-hop walk then reaches STA257H1's record |
| **mh03** What is the corequisite of the 100-level course CSC236H1 assumes? | CSC236H1 → recommended preparation CSC165H1 | Started at CSC236H1 and at the department `CSC` (the word "CSC"). Without the requirement edge, it filled the chunks with the department's other courses | The "recommended preparation" edge is a model fact | Same. A bare department code in a question could also be given less weight than a course |
| **mh05** What are the hours of the STA course CSC311H1 excludes? | CSC311H1 → excluded STA314H1 | Started at CSC311H1 and at department `STA`, and took STA courses one hop away, but not STA314H1 | The `EXCLUDES` edge is a model fact. RAG found STA314H1 because the question repeats its title words | Same |

**After M15:** all three are found. mh02 and mh03 through the link edges (STA261H1 → STA257H1,
CSC236H1 → CSC165H1), mh05 through the new ranking (STA314H1's title shares the question's words);
details in [link-edges.md](link-edges.md).

**Common cause (M14):** each failure needs a relation that only the model reads. Without that extraction,
GraphRAG is a graph of structure (departments, breadth categories, renumbering, MIT topics). It
already beats RAG where the question names its entities. At M14 it could not follow requirement chains.

**Second weakness:** a department code in the question ("CSC", "STA") is a weak start. Its
one-hop neighborhood is dozens of courses, and they crowd out better chunks. Re-ranking
(M15) was measured on hybrid search only, not on the graph's chunks ([reranking.md](reranking.md)).

## Not run (paid)

1. The paid extraction run, about $3. Then the graph is rebuilt automatically, and the
   retrieval-only runs are free to repeat.
2. Answers and judge for both modes, 2 × 30 questions:
   ```
   python eval/run_eval.py run --setting small
   python eval/run_eval.py run --mode graph
   python eval/run_eval.py compare eval/results/small eval/results/graph --out eval/results/comparison.md
   ```
3. Ten answers per mode checked by hand (`hand_check.csv`), and the judge's agreement with them.
