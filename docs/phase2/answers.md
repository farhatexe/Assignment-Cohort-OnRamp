# Cited answers (Phase 2)

`POST /ask` answers a question from the indexed pages. Every sentence of the answer cites the
exact page and a quote from it. If the pages do not contain the answer, it says so.
Code: `AnswerService` (`Scraper.Infrastructure/Answering`); prompts in
`Scraper.Infrastructure/Prompts/answer.*.md`.

## How it works

1. **Retrieve.** [Hybrid search](hybrid-search.md) finds the best chunks. The model sees the top
   8: at most 3 from one page, and, when more than one site was found, 2 places kept for the
   other sites, so a question about two universities gets evidence from both.
2. **Answer.** Claude Opus 5.5 (role `Answer`, decision D1) gets the numbered chunks, each with
   its title, URL and site. It must return JSON (structured output): claims, each citing a source
   number and a quote copied from that source, and `answerable`.
3. **Check.** The citations are checked here, not trusted:
   - a citation to a source number that was not retrieved is removed;
   - a citation whose quote is not in that source is removed (case, spacing and typographic
     quotes are ignored when comparing);
   - a claim with no citation left is dropped, so no fact appears without evidence;
   - if nothing is left, or the model said `answerable: false`, the answer is
     **"The sources do not say."**

   The response counts what was removed (`removedCitations`, `droppedClaims`).
4. **No chunks found:** the refusal is returned without calling the model (no cost).

The prompt treats page text as data: the sources sit inside `<sources>`, and a page that
contains `</sources>` cannot close that block.

## The request

```json
POST /ask
{ "question": "What are the prerequisites for CHEM 341?", "mode": "rag", "site": null, "setting": "small", "topK": 8 }
```

| Field | Default | |
|---|---|---|
| `question` | required | 1–1000 characters |
| `mode` | `rag` | `rag`, or `graph` (GraphRAG, M12; answers 501 until then). Anything else: 400 |
| `site` | all sites | |
| `setting` | `small` | `small` or `large` |
| `topK` | 8 | chunks the model sees, 1–20 |

## The answer

The shape (values shortened):

```json
{
  "answerable": true,
  "text": "<claim one> [1] <claim two> [2][1]",
  "claims": [{ "text": "<claim one>", "citations": [1] }, { "text": "<claim two>", "citations": [2, 1] }],
  "citations": [{ "number": 1, "url": "https://catalog.colostate.edu/...", "title": "...", "site": "csu-catalog",
                  "snippet": "<words copied from the page>", "chunkId": 123, "documentId": "...", "version": 1 }],
  "missing": null,
  "removedCitations": 0, "droppedClaims": 0,
  "retrieved": [{ "source": 1, "url": "...", "score": 0.033 }],
  "model": "claude-opus-5-5", "warnings": []
}
```

`missing` says what part of the question the sources do not cover, for partial answers.
`retrieved` lists every chunk the model saw, for checking and for the evaluation.

## Errors and limits

| Case | Status |
|---|---|
| Invalid input | 400, with each field's error |
| Not logged in | 401 (viewer or admin) |
| More than 20 questions a minute from one user | 429 (each question is a paid call) |
| `mode` = `graph` | 501 until M12 |
| SQL Server | 501 (PostgreSQL only, decision D4) |
| No API key, the model is down, or its answer is not the expected JSON | 503, with the reason |

Every call is logged with its tokens and cost in `ModelCalls` ([models.md](models.md)).

## Running without a key

With `AI_CHAT_PROVIDER=Fake` in `.env`, the whole flow runs at no cost. The fake model quotes the
first line of source 1, marked "[Fake model, no API key]". The integration tests use a scripted
model the same way: good quotes, invented quotes, unknown sources, refusals, and two-site questions.

## Retrieval and answer in the request

The spec runs embedding and LLM work as queued jobs, but lets the question endpoint "perform
retrieval and answer generation". `/ask` embeds only the question and makes one answer call;
pages are only ever embedded by the workers.
