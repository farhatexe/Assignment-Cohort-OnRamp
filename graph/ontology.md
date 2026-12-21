# Ontology: the course-catalog knowledge graph

The graph holds the courses of the three crawled catalogs and how they relate: what each course
requires, what it excludes, what it covers. It is **fixed**: extraction may only produce the
types below, and anything else is rejected (no free-form relation names). The machine-readable
copy is [`ontology.json`](ontology.json); extraction validates against it (M9).

It was written from the crawled pages, not from the spec's example. The example has instructors,
but none of our sites names them: MIT's pages show an empty "Instructor" heading, and CSU and
Toronto list none. An `Instructor` type would stay empty, so it is left out. Two of the
evaluation's unanswerable questions (`un01`, `un03`) test exactly that.

## Node types (5)

| Type | Identity key | Properties | Where it comes from |
|---|---|---|---|
| `Institution` | `csu`, `uoft`, `mit` | name | Fixed: one per real site |
| `Department` | `{institution}:{code}` (CSU, Toronto), `{institution}:{name}` (MIT) | name, code | CSU's `subject` selector field ("Chemistry (CHEM)"); the Toronto code's prefix (`CSC`); MIT's "Departments" list |
| `Course` | `{institution}:{code}`; MIT adds the term: `mit:18.06:spring-2010` | code, title, credits, hours, level, term, termsOffered, url, crawled | The course header: CSU's record line, Toronto's page title, MIT's `courseNumber` selector field |
| `Topic` | the topic's name, lower case | name | A closed list of 82 MIT OpenCourseWare topics (below) |
| `BreadthCategory` | `uoft:{number}` | name, number | Toronto's "Breadth Requirements" line, for example "The Physical and Mathematical Universes (5)" |

**Why MIT courses include the term.** An OpenCourseWare page is one run of a course, and runs
with the same number can differ completely. Two `12.491` pages were crawled: an organic
geochemistry seminar (Fall 2005) and Biogeochemistry of Sulfur (Fall 2007). They are two nodes.

**Courses that were not crawled.** A prerequisite or exclusion may name a course whose page was
not crawled: Toronto pages mention 708 codes, but only 443 pages were crawled. Such a course
becomes a node with `crawled: false` and just its code, so the first step of a chain is kept.
When its page is indexed later, the same key fills in the rest.

## Edge types (9)

| Type | From → To | Properties | Meaning | Source |
|---|---|---|---|---|
| `REQUIRES` | Course → Course | `kind`, `group`, `minGrade`, `concurrent` | Must (or should) be taken first | LLM |
| `EXCLUDES` | Course → Course | – | Credit is not allowed for both | LLM |
| `CROSS_LISTED_AS` | Course → Course | – | The same course offered under another code | LLM |
| `REPLACES` | Course → Course | – | The course's earlier number | Toronto: rules ("Previous Course Number"). Elsewhere: LLM |
| `COVERS` | Course → Topic | – | The course teaches this topic | MIT: the page's topic list. CSU and Toronto: LLM, from the closed list |
| `IN_DEPARTMENT` | Course → Department | – | | Rules (code prefix, selector field) |
| `PART_OF` | Department → Institution | – | | Rules |
| `COUNTS_FOR` | Course → BreadthCategory | – | Satisfies a Toronto breadth requirement | Rules |
| `LINKS_TO` | Course → Course | `text`, `ordinal` | The course's page links the other course (bonus, M15) | Phase 1 link table |

`LINKS_TO` comes from Phase 1's link table, not from the text: a Toronto course page links every
course its requirements and exclusions name. It says only that the page points at the course, not
why. See [docs/phase2/link-edges.md](../docs/phase2/link-edges.md).

`EXCLUDES` and `CROSS_LISTED_AS` are symmetric: each is stored once, in the direction the page
states it, and traversal follows it both ways.

**`REQUIRES` keeps the logic of the requirement.** Requirements are AND-of-OR:
"(CS 220 and CS 165) and (MATH 155 or MATH 156 or MATH 160)" is three groups. Courses in the same
`group` are alternatives; every group is needed.

| Property | Values | Example |
|---|---|---|
| `kind` | `prerequisite`, `corequisite`, `recommended` | Toronto's "Recommended Preparation" is `recommended`, as the spec's example does with "recommended" |
| `group` | 1, 2, 3, … | CS 445: `CS 165` group 1; `CS 345` or `DSCI 445` group 2 |
| `minGrade` | as written, or empty | `C` (CSU), `60%` (Toronto) |
| `concurrent` | true or false | CSU's "may be taken concurrently" |

As in the spec's example, a new qualifier becomes a property of an existing edge type, never a
new type.

## What is not extracted by the LLM

Structured facts are reused, never asked again (spec 7.2):

| Fact | Taken from |
|---|---|
| Course code, title, credits (CSU) | The record header, the same pattern the chunker uses: `CS 320 Algorithms--Theory and Practice Credits: 3 (3-0-0)` |
| Course code, title (Toronto) | The page title: `CSC311H1: Introduction to Machine Learning` |
| Course number, term, level (MIT) | The `courseNumber` selector field: `18.06 \| Spring 2010 \| Undergraduate` |
| Department | CSU's `subject` selector field; Toronto's code prefix; MIT's "Departments" list |
| MIT topics | The page's "Topics" list, matched to the closed list |
| Breadth category, hours (Toronto) | Their labelled lines |

The LLM reads the requirement, exclusion and cross-listing sentences, plus the description (for
the topics of CSU and Toronto courses).

## Identity and normalization

A course is identified by **institution + normalized code**, never by its title.

| Institution | Normalized code | Pattern | Examples |
|---|---|---|---|
| CSU | Upper case, one space between subject and number | `^[A-Z]{1,4} \d{3}[A-Z0-9]{0,2}$` | `cs320`, `CS-320` → `CS 320`; one-letter subjects too: `E 140` (English) |
| Toronto | Upper case, no spaces; the campus suffix is part of the code | `^[A-Z]{3}[A-D0-9]\d{2}[HY]\d$` | `csc 311 h1` → `CSC311H1` |
| MIT | Upper case; a note in brackets is removed | `^[A-Z0-9]{1,4}\.[A-Z0-9-]{1,8}$` | `14.310x` → `14.310X`; `18.650 (formerly 18.443)` → `18.650` |

All 7,729 CSU codes, 443 Toronto codes and 118 MIT numbers in the crawl match their pattern
(checked when this document was written).

**Rules that prevent unsafe merges:**

1. **Never across institutions.** CSU's `CS 445` and Toronto's `CSC311H1` are both machine
   learning courses, but they stay two nodes. A question that compares them follows `COVERS` to
   a shared `Topic`.
2. **Never by similar names.** Two titles that look alike never make one node.
3. **The campus suffix counts.** Toronto's `CSC207H1` (St. George) and `CSC207H5` (Mississauga)
   are different courses. A code without its suffix (`CSC207`) is ambiguous: it is logged and
   not linked.
4. **A renumbered course is not merged.** "Previous Course Number CSC411H1" becomes
   `CSC311H1 REPLACES CSC411H1`, not an alias, because pages still name the old number as an
   exclusion. A merge would turn that exclusion into a loop.
5. **A code that matches no pattern is rejected**, and so is any edge that uses it.

**Aliases.** Every form a node was written in is kept as an alias, for example `CS165`,
`CS 165`, the title `CS2--Data Structures`, and CSU's subject name `Chemistry`. Questions are
matched against keys and aliases. Each merge records the rule that made it, so it can be audited
and undone (hand check of 20 merges: M10). Institutions also have fixed short names
(`aliases` in `ontology.json`): `CSU`, `Toronto`, `U of T`, `MIT`, `OCW`, ...

**Topics** match the closed list exactly, ignoring case and spacing: `machine learning` matches
nothing, because the list says `Artificial Intelligence`. MIT's flattened topic lines are split
against the list: "Mathematics Linear Algebra" gives `Mathematics` and `Linear Algebra`.

## Validation (what extraction rejects)

An extracted item is rejected, and logged with the reason, when:

- its type is not one of the edge types the model states (`LINKS_TO` comes from links only), or its end types do not match the table;
- a property is not declared for that type, or its value is outside the declared values;
- a course code does not match its institution's pattern;
- a topic is not in the closed list;
- its supporting text (`span`) is not in the chunk;
- an edge points from a course to itself.

## The closed topic list (82)

These are the topics of the MIT OpenCourseWare topic pages that were crawled:

Aerospace Engineering · Algebra and Number Theory · Algorithms and Data Structures · Anatomy and
Physiology · Applied Mathematics · Architecture · Artificial Intelligence · Atmospheric Science ·
Atomic, Molecular, Optical Physics · Biological Engineering · Biology · Biomedicine · Biophysics ·
Business · Chemistry · Chinese · Classical Mechanics · Climate Studies · Communication · Computer
Networks · Computer Science · Criticism · Developmental Biology · Earth Science · Econometrics ·
Economics · Electrical Engineering · Electromagnetism · Electronics · Engineering · Environmental
Science · Ethics · Fluid Mechanics · Functional Genomics · Genetics · Geobiology · Geochemistry ·
Geology · Geophysics · Health Care Management · Health and Medicine · History · Humanities ·
Hydrodynamics · Information Technology · Innovation · Japanese · Language · Leadership · Linear
Algebra · Linguistics · Literature · Management · Mathematics · Mechanical Engineering · Molecular
Biology · Nonfiction Prose · Nuclear Physics · Ocean Engineering · Oceanography · Operations
Management · Organizational Behavior · Phonology · Physics · Planetary Science · Political
Science · Probability and Statistics · Project Management · Public Administration · Relativity ·
Science · Signal Processing · Social Science · Sociology · Software Design and Engineering ·
Systems Engineering · Systems Optimization · Telecommunications · Theoretical Physics ·
Thermodynamics · Topology and Geometry · Urban Studies

## Size

| | CSU | Toronto | MIT |
|---|---:|---:|---:|
| Course records | 7,729 lines, 7,440 courses (289 are listed twice on their page) | 443 pages | 118 pages |
| …with prerequisites | 4,174 | 313 (+83 corequisites, 90 recommended) | – |
| …with an exclusion | 1,280 | 233 | – |
| …cross-listed ("Also Offered As") | 429 | – | – |
| …with a previous number | – | 77 | 1 |
| …with a breadth category | – | 404 | – |

About 7,900 course records (7,440 CSU, 443 Toronto; MIT needs no model) go to the extraction model (Claude Haiku 5.5, decision D1). The
cost estimate, and the 50-record test that comes first, are in [extraction.md](../docs/phase2/extraction.md).

## Example

From CSU's CS 445 record (chunk text, version 1):

> CS 445 Introduction to Machine Learning Credits: 4 (3-2-0) … Prerequisite: (CS 165 with a
> minimum grade of C) and (CS 345 with a minimum grade of C or DSCI 445 with a minimum grade of C
> and DSCI 235 with a minimum grade of C) and (DSCI 369 … or MATH 229 … or MATH 369 …) …
> Credit not allowed for both: CS 445 and CS 480A3.

| Edge | From | To | Properties |
|---|---|---|---|
| REQUIRES | csu:CS 445 | csu:CS 165 | prerequisite, group 1, minGrade C |
| REQUIRES | csu:CS 445 | csu:CS 345 | prerequisite, group 2, minGrade C |
| REQUIRES | csu:CS 445 | csu:DSCI 445 | prerequisite, group 2, minGrade C |
| REQUIRES | csu:CS 445 | csu:DSCI 235 | prerequisite, group 2, minGrade C |
| REQUIRES | csu:CS 445 | csu:DSCI 369, csu:MATH 229, csu:MATH 369 | prerequisite, group 3, minGrade C (three edges) |
| EXCLUDES | csu:CS 445 | csu:CS 480A3 | |
| COVERS | csu:CS 445 | Artificial Intelligence | |

The code, title, credits (4) and department (`csu:CS`) come from the header and the selector
field, not from the LLM.

`DSCI 445 and DSCI 235` together are one alternative in group 2: an AND inside an OR. The flat
`group` model cannot express that exactly. The edge to `DSCI 235` is kept with
`group 2` and the original text stays in the evidence span, so an answer can quote the exact
rule. This is a known limit of the model, written down rather than hidden.
