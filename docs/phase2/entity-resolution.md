# Entity resolution and the merge check (Phase 2, M10)

Extraction (M9) stores facts page by page. Resolution joins them into **one node per real entity**:
CS 165 is one node whether it comes from its own record or from the prerequisites of ten other
courses. Code: `EntityResolver` (`src/Scraper.Core/Graph`).

## Rules

Facts already carry normalized keys (institution + normalized code; MIT adds the term; see
[graph/ontology.md](../../graph/ontology.md)), so resolution joins facts **by key, never by
similar names**.

| Situation | What resolution does |
|---|---|
| The same key on several pages | One node. Its own page wins a property conflict; the conflict is recorded |
| An edge points at a course with no page of its own | A **stub** node (`crawled: false`) with just its code. It fills in if the page is crawled later |
| An edge end that is not a valid course code or closed-list topic, or has the wrong type | Not used; recorded as a problem |
| The same edge stated by several pages | One edge with several pieces of evidence (a symmetric edge stated both ways too) |
| Two runs of an MIT course (`12.491`, 2005 and 2007) | Two nodes; the bare number `12.491` is an alias of both |
| A renumbered course (`CSC311H1`, previously `CSC411H1`) | Two nodes joined by `REPLACES`, never merged |
| The same title at two institutions | Two nodes, never merged |

**Aliases.** Every node keeps the names it can be asked by:
- **Course:** its code, the CSU code without its space (`CS165`), its title, and every other written
  form found in supporting text.
- **Department:** its name and code.
- **Institution:** its fixed short names (`CSU`, `Toronto`, `U of T`, `MIT`, `OCW`).

**Merges.** Every node made from more than one page is a merge, recorded with the rule that made it:

| Rule | Example |
|---|---|
| `course: other written form` | `CS165` in one prerequisite, `CS 165` in its own record |
| `course: same code on another page` | `ANT200Y1`'s own page, and `ARH100Y1`'s "Previous Course Number ANT200Y1" |
| `course: not crawled, named by several pages` | `MAT137Y1`, the earlier number of both `MAT148H1` and `MAT149H1` |
| `department: same subject code` | Every Toronto `CSC…` page joins `uoft:CSC` |
| `department: same name (MIT)` | Every OCW page listing "Mathematics" joins `mit:mathematics` |
| `breadth: same number` | Every Toronto page in breadth category 5 |

## Size (structural facts of the crawled pages)

8,379 nodes and 9,322 edges, 77 merges, no problems. The model's facts (M9's paid run) add the
requirement, exclusion and topic edges, and with them most course merges (written forms and
stubs named by prerequisites).

## Merge check (20 merges)

The sample is fixed: the merge rules take turns, and within a rule merges are ordered by a hash
of their key. Each merge was checked against the pages' own text (`EntityResolverTests` prints
the sample).

**First sample: 19 of 20 correct.** The wrong one was `mit:unknown`. Four MIT "RES." resource
pages name no department, and the reader gave all four the same placeholder department, joining
unrelated pages. Fixed: a page that names no department gets no department edge.
**Sample after the fix: 20 of 20 correct.**

| # | Node | Rule | Evidence | Correct |
|---:|---|---|---|---|
| 1 | `uoft:4` | breadth: same number | 43 pages state "Living Things and Their Environment (4)" | Yes |
| 2 | `uoft:MAT137Y1` | course: not crawled, named by several pages | MAT148H1 and MAT149H1: "Previous Course Number MAT137Y1" | Yes |
| 3 | `uoft:ANT200Y1` | course: same code on another page | Its own page, and ARH100Y1 (same title): "Previous Course Number ANT200Y1" | Yes |
| 4 | `mit:mechanical-engineering` | department: same name (MIT) | 7 pages, numbers 2.019 … 2.79J, RES.2-002 | Yes |
| 5 | `uoft:RLG` | department: same subject code | 7 pages, all RLG codes | Yes |
| 6 | `uoft:1` | breadth: same number | 36 pages: "Creative and Cultural Representations (1)" | Yes |
| 7 | `uoft:VIC150Y1` | course: not crawled, named by several pages | VIC152H1 and VIC153H1: "Previous Course Number VIC150Y1" | Yes |
| 8 | `mit:biology` | department: same name (MIT) | 7.16 and 7.89J | Yes |
| 9 | `uoft:ANT` | department: same subject code | 33 pages, all ANT codes | Yes |
| 10 | `uoft:2` | breadth: same number | 44 pages: "Thought, Belief and Behaviour (2)" | Yes |
| 11 | `uoft:SMC219Y1` | course: not crawled, named by several pages | BMS100H1 and BMS200Y1: "Previous Course Number SMC219Y1" | Yes |
| 12 | `mit:edgerton-center` | department: same name (MIT) | EC.701J and EC.722 | Yes |
| 13 | `uoft:INS` | department: same subject code | 5 pages, all INS codes | Yes |
| 14 | `uoft:3` | breadth: same number | 133 pages: "Society and its Institutions (3)" | Yes |
| 15 | `uoft:VIC186Y1` | course: not crawled, named by several pages | VIC186H1 and VIC189H1: "Previous Course Number VIC186Y1" | Yes |
| 16 | `mit:global-studies-and-languages` | department: same name (MIT) | 21G.049, 21G.107, 21G.504 | Yes |
| 17 | `uoft:PHY` | department: same subject code | 19 pages, all PHY codes | Yes |
| 18 | `uoft:5` | breadth: same number | 148 pages: "The Physical and Mathematical Universes (5)" | Yes |
| 19 | `uoft:MAT235Y1` | course: not crawled, named by several pages | MAT235H1 and MAT236H1: "Previous Course Number MAT235Y1" | Yes |
| 20 | `mit:electrical-engineering-and-computer-science` | department: same name (MIT) | 15 pages, numbers 6.033 … 6.977, RES.6-006 | Yes |

The check was done by reading the stored page text for each merge. It is re-run on the full
graph once the model's facts are in (the paid extraction run): those add the `course: other
written form` merges, which this sample cannot contain yet.
