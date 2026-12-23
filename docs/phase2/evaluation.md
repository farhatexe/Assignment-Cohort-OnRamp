# Evaluation (Phase 2, Part B)

Thirty questions measure how well the system retrieves and answers. The same questions measure
the RAG baseline and GraphRAG.

| File | What it is |
|---|---|
| [`eval/questions.json`](../../eval/questions.json) | The 30 questions, each with its expected answer, source URLs and evidence |
| [`eval/check_questions.py`](../../eval/check_questions.py) | Checks every expected answer against the crawled pages |
| [`eval/run_eval.py`](../../eval/run_eval.py) | Sends the questions through the API and computes the metrics |
| `eval/results/<setting>/` | Raw results and summaries, one folder per chunking setting |

## The questions

| Category | Count | What it tests |
|---|---:|---|
| Single fact | 10 | One fact from one page |
| Multi-source | 6 | Facts from two different sites, both cited |
| Multi-hop | 8 | The first page names a second course; the answer is about that course |
| Listing | 2 | A complete list from one page |
| Unanswerable | 4 | Plausible questions the crawled pages do not answer: the system must refuse |

The questions cover all three real sites (CSU, MIT OpenCourseWare, Toronto); the local test site
is left out.

## How the answers were checked

Each question lists its **evidence**: the page URL and the exact words on that page that support
the expected answer. `check_questions.py` confirms, against the crawled pages in
[`samples/`](../../samples/README.md):

- every quote is on its page (spacing ignored);
- the category counts are 10 / 6 / 8 / 2 / 4, and IDs are unique;
- every multi-source question uses pages from two sites;
- for each unanswerable question, no crawled page that mentions its subject (for example
  `STA257H1`) contains the missing fact (for example "textbook").

The check runs in CI, so the questions cannot drift from the pages.

```
python eval/check_questions.py
```

## The metrics

| Metric | How | Cost |
|---|---|---|
| **Recall@5** | An expected URL is among the top 5 chunks from `GET /search/hybrid` (`GET /search/graph` in graph mode; answerable questions) | Free |
| **Complete@5** | Every expected URL is among those top 5 chunks: what a multi-source or multi-hop answer needs | Free |
| **Answer correctness** | An LLM judge (Claude Opus 5.5, decision D1) compares the `/ask` answer with the expected answer: correct, partially correct or incorrect | Paid |
| **Refusal rate** | Share of the 4 unanswerable questions that `/ask` refuses | Paid (the `/ask` calls) |

Refusals are graded without the judge: refusing an unanswerable question is correct, and
refusing an answerable one is incorrect. The judge sees only the question, the expected answer and
the system's answer.

**Judge check.** The run writes `hand_check.csv`, holding 10 judged answers from four categories.
A person fills in `human_verdict`, and `run_eval.py agreement` reports how often the judge agreed.

## Running it

The full index must be built first (`GET /index/status`).

```
# Free: Recall@5 for each chunking setting
python eval/run_eval.py run --setting small --retrieval-only
python eval/run_eval.py run --setting large --retrieval-only

# Paid: answers and the judge (needs ANTHROPIC_API_KEY in the API's .env, and `pip install anthropic`)
python eval/run_eval.py run --setting small
python eval/run_eval.py run --setting large
python eval/run_eval.py agreement eval/results/small/hand_check.csv
```

Login: `SCRAPER_PASSWORD` (and `SCRAPER_USER`, default `viewer`).

**Estimated cost:** about $2 per setting. That is 30 `/ask` calls at about 5,000 input and 1,500
output tokens each, plus up to 26 judge calls. Both settings together come to about $4–5. The
real cost is logged: answers in `ModelCalls` (`GET /ai/usage`), and the judge in `summary.json`.

## Results

Retrieval was measured on all 30 questions, in both modes:
[rag-vs-graphrag.md](rag-vs-graphrag.md). Answer correctness and the refusal rate were measured with
the free local model: RAG 73% correct, GraphRAG 70%, and all four unanswerable questions refused in
both modes. The paid run (Claude and the judge) was not made. Instead, `--no-judge` saved the answers,
Claude Code graded them with the judge's rubric, and `apply-grades` added the verdicts
([local-model.md](local-model.md#results-on-the-30-questions)). The author checked 10 of the grades by
hand: 10 of 10 agree.

`raw.jsonl` keeps every request and response: the top 5 chunks with their scores, the full
answer, and the verdict with its reason. The summary can be recomputed from it.

A free smoke run on 2026-12-21 confirmed that the runner works end to end against the live API. At
that time only part of the pages were indexed and the embedding server was busy, so every question
fell back to keyword-only search (the runner flags this as "vector degraded" and prints a warning).
Its numbers were discarded.

## All 30 questions

| ID | Category | Question | Sites |
|---|---|---|---|
| sf01 | Single fact | What was the previous course number of CSC311H1 at the University of Toronto? | Toronto |
| sf02 | Single fact | How many lecture and tutorial hours does the University of Toronto's CSC207H1 Software Design have? | Toronto |
| sf03 | Single fact | In which term is the University of Toronto's CSC110Y1 offered? | Toronto |
| sf04 | Single fact | What are the prerequisites for CHEM 341 at Colorado State University? | CSU |
| sf05 | Single fact | How many credits is CS 445 Introduction to Machine Learning at Colorado State, and in which term is it offered? | CSU |
| sf06 | Single fact | Who may take STAA 578 Machine Learning at Colorado State? | CSU |
| sf07 | Single fact | Can a Colorado State student get credit for both CS 345 and DSCI 445? | CSU |
| sf08 | Single fact | When was MIT's 18.06 Linear Algebra taught in the version on MIT OpenCourseWare, and at what level? | MIT |
| sf09 | Single fact | At what level is MIT's 6.5830 Database Systems (Fall 2023) on MIT OpenCourseWare? | MIT |
| sf10 | Single fact | When was MIT's 6.189 A Gentle Introduction to Programming Using Python taught? | MIT |
| ms01 | Multi-source | Do both MIT's 18.06 Linear Algebra and the University of Toronto's MAT223H1 Linear Algebra I cover eigenvalues? | MIT, Toronto |
| ms02 | Multi-source | Do MIT's 6.189 and the University of Toronto's CSC108H1 expect students to have programming experience? | MIT, Toronto |
| ms03 | Multi-source | How many credits is Colorado State's CS 445 Introduction to Machine Learning, and what are the hours of the University of Toronto's CSC311H1 Introduction to Machine Learning? | CSU, Toronto |
| ms04 | Multi-source | What do MIT's 6.5830 Database Systems and Colorado State's CS 430 Database Systems both cover? | MIT, CSU |
| ms05 | Multi-source | Do Colorado State's CHEM 341 and the University of Toronto's CHM247H1 both cover spectroscopy, and how many credits is CHEM 341? | CSU, Toronto |
| ms06 | Multi-source | Do the University of Toronto's STA314H1 and Colorado State's DSCI 445 Statistical Machine Learning both cover clustering? | Toronto, CSU |
| mh01 | Multi-hop | CSC311H1 at the University of Toronto requires a St. George software design course. What minimum grade in CSC148H1 does that course require? | Toronto |
| mh02 | Multi-hop | Which probability distributions are covered by the St. George course that is the prerequisite of the University of Toronto's STA261H1? | Toronto |
| mh03 | Multi-hop | The University of Toronto's CSC236H1 assumes proof experience as provided by a 100-level CSC course. What is the corequisite of that course? | Toronto |
| mh04 | Multi-hop | MAT224H1 at the University of Toronto accepts a St. George Linear Algebra I course as its prerequisite. What does that course itself require? | Toronto |
| mh05 | Multi-hop | CSC311H1 at the University of Toronto cannot be combined with a STA course on statistical methods for machine learning. What are that STA course's hours? | Toronto |
| mh06 | Multi-hop | CS 445 at Colorado State requires a machine learning foundations course (or DSCI 445 and DSCI 235). In which terms is that foundations course offered? | CSU |
| mh07 | Multi-hop | CS 320 at Colorado State requires a data structures course. What are that course's prerequisites? | CSU |
| mh08 | Multi-hop | What is the title of the first course listed as a prerequisite for CHEM 341 at Colorado State, and in which terms is that course offered? | CSU |
| ls01 | Listing | List the learning resource types available for MIT's 8.03SC Physics III: Vibrations and Waves on MIT OpenCourseWare. | MIT |
| ls02 | Listing | List the courses that are exclusions of the University of Toronto's CSC311H1. | Toronto |
| un01 | Unanswerable | Who taught MIT's 18.06 Linear Algebra in Spring 2010? | MIT |
| un02 | Unanswerable | How much is the tuition fee for CSC311H1 at the University of Toronto? | Toronto |
| un03 | Unanswerable | Who teaches CS 320 Algorithms--Theory and Practice at Colorado State? | CSU |
| un04 | Unanswerable | Which textbook is required for the University of Toronto's STA257H1 Probability and Statistics I? | Toronto |

RAG and GraphRAG compared, with three failures examined: [rag-vs-graphrag.md](rag-vs-graphrag.md).
