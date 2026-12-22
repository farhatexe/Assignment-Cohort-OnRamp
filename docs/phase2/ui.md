# The Ask page and the graph view (Phase 2, M13)

Two pages in the web UI (`Scraper.Web`, http://localhost:8080). They log in the same way as the
Phase 1 pages: the user's API token stays in their encrypted cookie and never reaches the browser.

## Ask (`/ask`)

- **Asking:** a question box and a **RAG / GraphRAG** toggle (mode `rag` or `graph`), plus an
  optional site. Asking is a form POST: each question is one paid model call, so a reload or a
  link never asks again by itself.
- **The answer:** each claim is followed by numbered citations `[1]` that **open the source
  page**. Under the answer is the list of sources (title, site, URL, a link to the stored
  version) with the quoted passage.
- **When it cannot answer:** a refusal shows "The sources do not say." and what was missing.
  The API's rate limit (20 questions a minute per user) shows as a plain message.
- **GraphRAG:** the page also shows the **subgraph used**: the start nodes (each links to the
  graph view), a drawing of the nodes and edges, and the facts the model was shown.
- **Details:** the chunks the model saw, folded.

## Graph view (`/graph`)

- **Search:** by code or name (`CS 445`, `CSC311H1`, `6.033`, `linear algebra`). One match
  opens directly; several are listed.
- **Neighborhood:** drawn with Cytoscape.js. Depth goes from 1 to 3, and the walk can be
  limited to one relation (for example only `REQUIRES`).
- **Labels:** a course shows its code; pointing at a node shows its full name. Relation names are
  drawn when there are 12 edges or fewer, and otherwise when you point at an edge.
- **Layout:** up to 60 nodes are spread out. More are drawn on rings: the start in the middle, its
  direct neighbors around it, then the next step out. The mouse wheel zooms.
- **Clicks:** clicking an **edge** shows the pages that state it, with the supporting text.
  Clicking a **node** moves the view to that node.
- **Nodes:** color and shape both show the type (course ●, department ■, institution ⬢,
  topic ◆, breadth category ▲), so color is never the only cue. The start node is larger. A
  course that was named but not crawled has a dashed border.
- **Table:** the same edges are listed in a table under the drawing, with their source pages.

Cytoscape.js 3.35.0 (MIT) ships with the app, in `src/Scraper.Web/wwwroot/lib/cytoscape/`, so the
drawing needs no internet. If the script does not run, the edge table still shows everything.

## Tests

`tests/Scraper.WebTests/AskAndGraphTests.cs` checks:
- the mode is posted, and claims are HTML-encoded;
- `[n]` opens the source URL, and the subgraph is shown;
- refusals and the rate limit are shown plainly;
- the graph view's search, neighborhood, edge table and embedded evidence work;
- an unknown node gets a message.
