# Phase 1 links as graph edges (bonus C+, M15)

Phase 1 stored every hyperlink of every page in the `Links` table (source page, target URL, link
text, position). M15 turns some of them into a ninth edge type, `LINKS_TO`: no model call, no cost.

## Why links help

A Toronto course page links every course that its requirements and exclusions name. The link text
is the course code:

```
STA261H1 page:  ... Prerequisite: STA257H1 (link) / STAB52H3 (link) ...  Exclusion: STA248H1 (link) ...
```

So `STA261H1 LINKS_TO STA257H1` reaches the prerequisite **before** the model has read the
requirement. The paid extraction was not run, so the graph has no `REQUIRES` edges. The link edge then
carries the step of the chain that multi-hop questions need. It does not say *why* the page links
the course (prerequisite, exclusion, or just mentioned). The fact line shown to the answer model
says so.

## Which links become edges

Code: `src/Scraper.Core/Graph/LinkEdges.cs`, called by the graph build.

| Rule | Reason |
|---|---|
| The source page states exactly one course | A CSU subject page lists dozens of courses, and the table does not say which course block a link sits in |
| The link text has a digit and is at most 15 characters | Course codes ("STA257H1", "6.033"), not "Home" or "Course Search" |
| The text names exactly one course node; otherwise the target page states exactly one course | The code is the stronger signal; the URL is the fallback |
| No link to itself; one edge per pair (the first link is kept) | A Toronto page links its own code |
| Both ends must be nodes of the graph | A course that was never crawled and is named by no fact has no node |

**Evidence.** Each edge has one evidence row: source `links`, the `Links` row id, the linking page,
the link text, and the linking course's own chunk.

**Updates.** The edges are rebuilt with the rest of the graph. The build watermark includes the
newest `Links` id, so a crawl that stores new links triggers a rebuild.

**Live result.** 1,780 edges, all from Toronto:
- MIT course pages link their own lecture and assignment pages, not other courses by code.
- CSU pages list many courses each.

## How retrieval uses them

`GraphRetriever` (M12) walks `LINKS_TO` together with the course relations, two hops deep. Two
changes make the reached course useful:

1. **The reached course's own record is added** to the chunks, right after the fact that reaches
   it. Before, only the fact's evidence was added, and that sits on the starting course's page.
2. **Reached courses are ranked.** A course whose title shares words with the question comes
   first. Then a stated relation comes before a bare link, and a link the seed's page makes comes
   before a link to it.

`GET /search/graph?links=false` leaves the edges out, for the comparison below.

## Effect on retrieval (free, retrieval only)

The 30 evaluation questions, `eval/results/graph/` and `eval/results/graph-nolinks/`, compared in
[comparison-links.md](../../eval/results/comparison-links.md). Complete@5 means every expected page
is among the top 5 chunks.

| Graph retrieval | Complete@5 multi-hop (8) | Complete@5 overall (26) |
|---|---:|---:|
| M14 (before M15) | 62% | 88% |
| M15 ranking, without link edges | 75% | 92% |
| M15 ranking, with link edges | **100%** | **100%** |

- The ranking alone fixes mh05: STA314H1, "Statistical Methods for Machine Learning", shares its
  title words with the question.
- The link edges fix mh02 (STA261H1 → STA257H1) and mh03 (CSC236H1 → CSC165H1).

**Caution: the ranking was tuned while looking at these failures.** To check that it is not fitted
to the 30 questions, six new two-step questions about Toronto courses were run once, without
further tuning:

| Question (shortened) | Pages needed (crawled?) | Hybrid RAG | Graph, no links | Graph, links |
|---|---|---:|---:|---:|
| What does the data-structures course CSC373H1 requires cover? | CSC373H1, CSC263H1 (no) | 1 | 1 | 1 |
| Hours of the linear algebra course MAT224H1 requires? | MAT224H1, MAT223H1 | 2 | 1 | 2 |
| Distributions of the probability course before STA302H1's prerequisite? | STA302H1, STA257H1 | 1 | 1 | 1 |
| Who may not take the systems course CSC369H1 requires? | CSC369H1 (no), CSC209H1 (no) | 0 | 0 | 0 |
| Exclusion of the probability course CSC384H1 requires? | CSC384H1 (no), STA247H1 | 0 | 0 | 1 |
| Hours of the theory course CSC263H1 requires? | CSC263H1 (no), CSC236H1 | 1 | 1 | 1 |
| **Crawled pages found** (7 can be found) | | **5** | **4** | **6** |

Links still help on new questions, though less than on the evaluation set.

These questions also showed a weakness:
- When a question names a course that was never crawled, only "Toronto" matched, and the walk
  started at the institution.
- Fixed in `abbd470`: an institution alone is a scope, so the walk then starts from search results
  within it.

## Limits

- Only Toronto gains edges (the two reasons are under "Live result" above).
- A link to a course that was never crawled is lost: there is no node to point at. 265 of the 708
  codes Toronto pages name were not crawled.
- With the paid extraction, `REQUIRES` and `EXCLUDES` edges would say what the link does not. The two
  would then overlap; the walk ranks a stated relation before a bare link.
