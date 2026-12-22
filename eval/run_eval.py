"""Part B evaluation runner: sends every question in eval/questions.json through the API.

    # Recall@5 only: hybrid search, no model calls, no cost
    python eval/run_eval.py run --setting small --retrieval-only

    # The same for GraphRAG: GET /search/graph (graph retrieval, no model call)
    python eval/run_eval.py run --mode graph --retrieval-only
    python eval/run_eval.py run --mode graph --retrieval-only --no-links   # without the link edges (bonus C+)
    python eval/run_eval.py run --setting small --retrieval-only --rerank  # hybrid + re-ranker (bonus A+)

    # Everything: /ask answers (Claude Opus), graded by an LLM judge (Claude Opus). Costs money.
    python eval/run_eval.py run --setting small
    python eval/run_eval.py run --mode graph

    # Free: answers from the configured model (AI_CHAT_PROVIDER=Local), graded afterwards by a reader.
    # --label keeps them apart from the other results (eval/results/small-local/, graph-local/);
    # --resume keeps the answers an interrupted run already has.
    python eval/run_eval.py run --setting small --no-judge --label local
    python eval/run_eval.py run --mode graph --no-judge --label local
    python eval/run_eval.py apply-grades eval/results/small-local --by "..."   # reads grades.csv: id,verdict,reason

    # RAG and GraphRAG side by side, per category, with the questions where they differ
    python eval/run_eval.py compare eval/results/small eval/results/graph

    # Agreement between the judge and a human on 10 hand-checked answers
    python eval/run_eval.py agreement eval/results/small/hand_check.csv

Login: SCRAPER_USER (default viewer) and SCRAPER_PASSWORD. Judge: ANTHROPIC_API_KEY and the
`anthropic` package (pip install anthropic). The API is at SCRAPER_API (default http://127.0.0.1:8081).

Per question it records:
  - Recall@5: an expected URL is among the top 5 chunks the answer model would see: GET /search/hybrid
    in mode rag, GET /search/graph in mode graph (answerable questions).
  - Answer correctness: the judge compares the /ask answer with the expected answer:
    correct, partially_correct or incorrect. A refusal of an answerable question is incorrect.
  - Refusal: an unanswerable question is right when /ask refuses ("answerable": false).

Results go to eval/results/<setting>/ (mode rag) or eval/results/graph/ (mode graph; always the small
chunks, which the graph's evidence points at): raw.jsonl (every request and response, so the numbers can
be recomputed), summary.json, summary.md, and hand_check.csv (10 answers for a human to grade).
"""
import argparse
import csv
import json
import os
import subprocess
import sys
import time
import urllib.error
import urllib.parse
import urllib.request
from collections import defaultdict
from datetime import datetime, timezone
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
CATEGORIES = ["single_fact", "multi_source", "multi_hop", "listing", "unanswerable"]
JUDGE_MODEL = "claude-opus-5-5"  # decision D1: Opus for answers and the judge
JUDGE_PRICE = {"input": 4.0, "output": 20.0}  # USD per million tokens
VERDICTS = ["correct", "partially_correct", "incorrect"]
# Ten answers a human grades to measure agreement with the judge: every category that the judge grades.
HAND_CHECK_IDS = ["sf01", "sf04", "sf08", "ms01", "ms04", "mh01", "mh05", "mh07", "ls01", "ls02"]

JUDGE_SYSTEM = """You grade answers to questions about university course catalogs.

You get a question, the expected answer (checked by hand against the source pages), and the system's answer. Decide whether the system's answer gives the facts in the expected answer:
- "correct": every fact the expected answer needs is there and nothing it says contradicts it. Different wording, extra correct detail, and citation markers such as [1] are fine.
- "partially_correct": some of the needed facts are right, but some are missing, or one is wrong.
- "incorrect": the main fact is missing or wrong, or the answer says the sources do not contain it.

Judge only against the expected answer, not your own knowledge. Give a one-sentence reason."""

JUDGE_SCHEMA = {
    "type": "object",
    "properties": {
        "verdict": {"type": "string", "enum": VERDICTS},
        "reason": {"type": "string"},
    },
    "required": ["verdict", "reason"],
    "additionalProperties": False,
}


class Api:
    """The scraper API, logged in once. The password is read from the environment and never printed."""

    def __init__(self, base, user, password):
        self.base = base.rstrip("/")
        self.token = self._call("POST", "/auth/token", {"userName": user, "password": password})[1]["accessToken"]

    def _call(self, method, path, body=None):
        headers = {"Content-Type": "application/json"}
        if getattr(self, "token", None):
            headers["Authorization"] = "Bearer " + self.token
        data = None if body is None else json.dumps(body).encode()
        request = urllib.request.Request(self.base + path, data=data, method=method, headers=headers)
        try:
            with urllib.request.urlopen(request, timeout=900) as response:
                return response.status, json.loads(response.read() or b"null")
        except urllib.error.HTTPError as error:
            return error.code, json.loads(error.read() or b"null")

    def hybrid(self, question, setting, limit=5, rerank=False):
        query = urllib.parse.urlencode({"q": question, "setting": setting, "limit": limit, "rerank": str(rerank).lower()})
        return self._call("GET", "/search/hybrid?" + query)

    def graph(self, question, limit=8, links=True):
        query = urllib.parse.urlencode({"q": question, "limit": limit, "links": str(links).lower()})
        return self._call("GET", "/search/graph?" + query)

    def ask(self, question, setting, mode="rag", rerank=False):
        return self._call("POST", "/ask", {"question": question, "setting": setting, "mode": mode, "rerank": rerank})


class Judge:
    """The LLM judge: Claude Opus with structured output (one JSON verdict per answer)."""

    def __init__(self, client=None):
        if client is None:
            import anthropic  # only needed when answers are graded

            client = anthropic.Anthropic()
        self.client = client
        self.input_tokens = 0
        self.output_tokens = 0

    def grade(self, question, expected, answer):
        response = self.client.beta.messages.create(
            model=JUDGE_MODEL,
            max_tokens=2000,
            betas=["server-side-fallback-2026-07-01"],
            fallbacks="default",
            system=JUDGE_SYSTEM,
            messages=[{"role": "user", "content": f"Question: {question}\n\nExpected answer: {expected}\n\nSystem's answer: {answer}"}],
            output_config={"effort": "high", "format": {"type": "json_schema", "schema": JUDGE_SCHEMA}},
        )
        self.input_tokens += response.usage.input_tokens
        self.output_tokens += response.usage.output_tokens
        if response.stop_reason == "refusal":
            return {"verdict": "incorrect", "reason": "The judge declined to grade this answer.", "judgeModel": response.model}
        text = next(b.text for b in response.content if b.type == "text")
        result = json.loads(text)
        result["judgeModel"] = response.model
        return result

    @property
    def cost(self):
        return (self.input_tokens * JUDGE_PRICE["input"] + self.output_tokens * JUDGE_PRICE["output"]) / 1_000_000


def recall_at_5(question, hybrid_items):
    """1 if an expected URL is among the top 5 retrieved chunks, 0 if not, None for unanswerable questions."""
    if not question["answerable"]:
        return None
    top = [item["url"] for item in hybrid_items[:5]]
    return int(any(url in top for url in question["expectedUrls"]))


def complete_at_5(question, hybrid_items):
    """1 if every expected URL is among the top 5 chunks (all the pages a multi-hop answer needs), None for unanswerable."""
    if not question["answerable"]:
        return None
    top = {item["url"] for item in hybrid_items[:5]}
    return int(all(url in top for url in question["expectedUrls"]))


def degraded(row):
    """True when the search behind this row, or behind its answer, fell back to keywords only."""
    return bool(row["hybridWarnings"]) or any(w.startswith("Vector search is unavailable") for w in (row.get("answer") or {}).get("warnings") or [])


def grade(question, ask_status, answer, judge):
    """The verdict for one answer: refusals and errors are decided here, the rest by the judge."""
    if ask_status != 200:
        return {"verdict": "error", "reason": f"/ask returned {ask_status}"}
    refused = not answer["answerable"]
    if not question["answerable"]:
        return {"verdict": "correct" if refused else "incorrect",
                "reason": "Refused, as expected." if refused else "Answered a question the sources cannot answer."}
    if refused:
        return {"verdict": "incorrect", "reason": "Refused a question the sources answer."}
    if judge is None:
        return None  # --no-judge: a reader grades it later (apply-grades)
    return judge.grade(question["question"], question["expectedAnswer"], answer["text"])


def summarize(rows):
    """Metrics per category and overall, from the raw rows (so they can be recomputed from raw.jsonl)."""
    def metrics(subset):
        recalls = [r["recallAt5"] for r in subset if r["recallAt5"] is not None]
        complete = [r["completeAt5"] for r in subset if r.get("completeAt5") is not None]
        graded = [r for r in subset if r.get("judgement")]
        verdicts = [r["judgement"]["verdict"] for r in graded]
        unanswerable = [r for r in graded if not r["answerable"]]
        answerable = [r for r in graded if r["answerable"]]
        return {
            "questions": len(subset),
            "recallAt5": round(sum(recalls) / len(recalls), 3) if recalls else None,
            "completeAt5": round(sum(complete) / len(complete), 3) if complete else None,
            "correct": round(verdicts.count("correct") / len(verdicts), 3) if verdicts else None,
            "partiallyCorrect": round(verdicts.count("partially_correct") / len(verdicts), 3) if verdicts else None,
            "refusalRate": round(sum(1 for r in unanswerable if r["refused"]) / len(unanswerable), 3) if unanswerable else None,
            "falseRefusals": sum(1 for r in answerable if r["refused"]) if answerable else None,
            "errors": verdicts.count("error"),
            "vectorDegraded": sum(1 for r in subset if degraded(r)),
        }

    by_category = {c: metrics([r for r in rows if r["category"] == c]) for c in CATEGORIES}
    return {"byCategory": by_category, "overall": metrics(rows),
            "ungraded": sum(1 for r in rows if "askStatus" in r and not r.get("judgement"))}


def markdown(summary, meta):
    def cell(value, percent=True):
        if value is None:
            return "-"
        return f"{value * 100:.0f}%" if percent else str(value)

    lines = [
        (f"# Evaluation: GraphRAG (mode `graph`)" if meta.get("mode") == "graph" else f"# Evaluation: setting `{meta['setting']}`")
        + (" (retrieval only)" if meta["retrievalOnly"] else ""),
        "",
        f"Run {meta['finishedAt']} on commit `{meta['commit']}`. "
        + (f"Answers: {meta['answerModel']}. " if meta.get("answerModel") else "")
        + (f"Graded by: {meta['gradedBy']}." if meta.get("gradedBy") else
           f"Judge: {meta['judgeModel'] or 'not run'}, cost ${meta['judgeCostUsd']:.2f} (answer costs are in the ModelCalls table)."),
        "",
        "| Category | Questions | Recall@5 | Complete@5 | Correct | Partly correct | Refusal rate | Errors | Vector degraded |",
        "|---|---:|---:|---:|---:|---:|---:|---:|---:|",
    ]
    for name, m in [*summary["byCategory"].items(), ("**overall**", summary["overall"])]:
        lines.append(f"| {name} | {m['questions']} | {cell(m['recallAt5'])} | {cell(m['completeAt5'])} | {cell(m['correct'])} | {cell(m['partiallyCorrect'])} | "
                     f"{cell(m['refusalRate'])} | {m['errors']} | {m['vectorDegraded']} |")
    if summary.get("ungraded"):
        lines += ["", f"**{summary['ungraded']} answers are not graded yet**: the Correct columns count only refusals and errors until `apply-grades` is run."]
    lines += ["", "Recall@5: an expected page is among the top 5 chunks; Complete@5: every expected page is (what a multi-source or "
              "multi-hop answer needs). Both count answerable questions only; the refusal rate counts unanswerable ones. "
              "\"Vector degraded\": questions where hybrid search fell back to keyword-only (the embedding server was busy)."]
    return "\n".join(lines) + "\n"


def apply_grades(folder, by):
    """Adds the verdicts in <folder>/grades.csv (id, verdict, reason) to a --no-judge run and rebuilds its summary."""
    folder = Path(folder)
    rows = [json.loads(line) for line in (folder / "raw.jsonl").read_text(encoding="utf-8").splitlines() if line.strip()]
    meta = json.loads((folder / "summary.json").read_text(encoding="utf-8"))["meta"]
    with open(folder / "grades.csv", encoding="utf-8", newline="") as f:
        grades = {r["id"]: r for r in csv.DictReader(f)}
    for row in rows:
        by_rule = row["askStatus"] != 200 or row["refused"] or not row["answerable"]
        if by_rule:
            if row["id"] in grades:
                raise SystemExit(f"{row['id']} is graded by rule (refusal, error or unanswerable): remove it from grades.csv")
            continue
        g = grades.get(row["id"]) or sys.exit(f"grades.csv has no verdict for {row['id']}")
        if g["verdict"] not in VERDICTS:
            raise SystemExit(f"{row['id']}: verdict must be one of {VERDICTS}")
        row["judgement"] = {"verdict": g["verdict"], "reason": g["reason"]}
    write_results(folder, rows, {**meta, "gradedBy": by})


def write_hand_check(rows, path):
    with open(path, "w", encoding="utf-8", newline="") as f:
        writer = csv.writer(f)
        writer.writerow(["id", "question", "expected_answer", "system_answer", "judge_verdict", "human_verdict"])
        for row in rows:
            if row["id"] in HAND_CHECK_IDS and row.get("judgement"):
                writer.writerow([row["id"], row["question"], row["expectedAnswer"], (row["answer"] or {}).get("text", ""),
                                 row["judgement"]["verdict"], ""])


def agreement(path):
    """Share of hand-checked answers where the human's verdict equals the judge's."""
    with open(path, encoding="utf-8") as f:
        rows = [r for r in csv.DictReader(f) if r["human_verdict"].strip()]
    bad = [r["id"] for r in rows if r["human_verdict"].strip() not in VERDICTS]
    if bad:
        raise SystemExit(f"human_verdict must be one of {VERDICTS}: {bad}")
    agree = sum(1 for r in rows if r["human_verdict"].strip() == r["judge_verdict"])
    return {"checked": len(rows), "agree": agree, "agreement": round(agree / len(rows), 3) if rows else None,
            "disagreements": [r["id"] for r in rows if r["human_verdict"].strip() != r["judge_verdict"]]}


def compare(a_dir, b_dir):
    """Two runs side by side (for example RAG and GraphRAG): metrics per category and the questions where they differ."""
    def load(path):
        path = Path(path)
        meta = json.loads((path / "summary.json").read_text(encoding="utf-8"))["meta"]
        rows = [json.loads(line) for line in (path / "raw.jsonl").read_text(encoding="utf-8").splitlines() if line.strip()]
        if meta.get("mode") == "graph":
            name = "GraphRAG" if meta.get("links", True) else "GraphRAG without links"
        else:
            name = f"RAG ({meta['setting']}" + (", re-ranked)" if meta.get("rerank") else ")")
        return name, meta, {r["id"]: r for r in rows}, summarize(rows)

    (a_name, a_meta, a_rows, a_sum), (b_name, b_meta, b_rows, b_sum) = load(a_dir), load(b_dir)

    def cell(value):
        return "-" if value is None else f"{value * 100:.0f}%"

    lines = [f"# {a_name} vs {b_name}", "",
             f"Runs: `{a_dir}` ({a_meta['finishedAt']}, commit `{a_meta['commit']}`) and `{b_dir}` ({b_meta['finishedAt']}, commit `{b_meta['commit']}`)."
             + (" Retrieval only: no answers were graded." if a_meta["retrievalOnly"] or b_meta["retrievalOnly"] else ""), "",
             f"| Category | Questions | Recall@5 {a_name} | Recall@5 {b_name} | Complete@5 {a_name} | Complete@5 {b_name} | Correct {a_name} | Correct {b_name} | Refusal rate {a_name} | Refusal rate {b_name} |",
             "|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|"]
    for category in [*CATEGORIES, "overall"]:
        a = a_sum["overall"] if category == "overall" else a_sum["byCategory"][category]
        b = b_sum["overall"] if category == "overall" else b_sum["byCategory"][category]
        label = "**overall**" if category == "overall" else category
        lines.append(f"| {label} | {a['questions']} | {cell(a['recallAt5'])} | {cell(b['recallAt5'])} | {cell(a['completeAt5'])} | {cell(b['completeAt5'])} | {cell(a['correct'])} | {cell(b['correct'])} | "
                     f"{cell(a['refusalRate'])} | {cell(b['refusalRate'])} |")

    def verdict(row):
        return (row.get("judgement") or {}).get("verdict")

    def key(row):
        return row["recallAt5"], row.get("completeAt5"), verdict(row)

    differ = [i for i in a_rows if i in b_rows and key(a_rows[i]) != key(b_rows[i])]
    lines += ["", "## Questions where they differ", "",
              f"| Question | Category | Recall@5 {a_name} | Recall@5 {b_name} | Complete@5 {a_name} | Complete@5 {b_name} | Verdict {a_name} | Verdict {b_name} |",
              "|---|---|---:|---:|---:|---:|---|---|"]
    for i in differ:
        a, b = a_rows[i], b_rows[i]
        lines.append(f"| {i} | {a['category']} | {a['recallAt5']} | {b['recallAt5']} | {a.get('completeAt5')} | {b.get('completeAt5')} | "
                     f"{verdict(a) or '-'} | {verdict(b) or '-'} |")
    if not differ:
        lines.append("| (none) | | | | | | | |")
    return "\n".join(lines) + "\n"


def run(args):
    questions = json.loads((ROOT / "eval" / "questions.json").read_text(encoding="utf-8"))["questions"]
    password = os.environ.get("SCRAPER_PASSWORD") or sys.exit("Set SCRAPER_PASSWORD (and SCRAPER_USER, default viewer).")
    api = Api(os.environ.get("SCRAPER_API", "http://127.0.0.1:8081"), os.environ.get("SCRAPER_USER", "viewer"), password)
    graph = args.mode == "graph"
    if not args.links and not (graph and args.retrieval_only):
        sys.exit("--no-links measures graph retrieval only: use it with --mode graph --retrieval-only")
    if args.retrieval_only and args.no_judge:
        sys.exit("--no-judge asks for answers without grading them; --retrieval-only asks for no answers")
    judge = None if args.retrieval_only or args.no_judge else Judge()
    setting = "small" if graph else args.setting
    if graph and args.rerank:
        sys.exit("--rerank re-orders hybrid search: use it with mode rag")
    folder = ("graph" + ("" if args.links else "-nolinks")) if graph else setting + ("-rerank" if args.rerank else "")
    folder += f"-{args.label}" if args.label else ""
    out = ROOT / "eval" / "results" / folder
    out.mkdir(parents=True, exist_ok=True)
    started = datetime.now(timezone.utc)

    # Written after every question, so an interrupted run loses nothing (--resume).
    progress = out / "progress.jsonl"
    rows = [json.loads(line) for line in progress.read_text(encoding="utf-8").splitlines()] if args.resume and progress.exists() else []
    rows = [r for r in rows if r.get("askStatus", 200) == 200 and not degraded(r)]  # failed and keyword-only answers are asked again
    progress.write_text("".join(json.dumps(r, ensure_ascii=False) + "\n" for r in rows), encoding="utf-8")
    done = {r["id"] for r in rows}
    for q in questions:
        if q["id"] in done:
            continue
        if graph:
            status, found = api.graph(q["question"], links=args.links)
            items = found.get("chunks", []) if status == 200 else []
        else:
            status, found = api.hybrid(q["question"], setting, rerank=args.rerank)
            items = found.get("items", []) if status == 200 else []
        row = {
            "id": q["id"], "category": q["category"], "question": q["question"], "answerable": q["answerable"],
            "expectedAnswer": q["expectedAnswer"], "expectedUrls": q["expectedUrls"],
            "hybridStatus": status, "hybridWarnings": [] if graph or status != 200 else found.get("warnings", []),
            "top5": [{"url": i["url"], "score": i["score"], "keywordRank": i["keywordRank"], "vectorRank": i["vectorRank"],
                      **({"rerankScore": i.get("rerankScore")} if args.rerank else {})} for i in items[:5]],
            "recallAt5": recall_at_5(q, items),
            "completeAt5": complete_at_5(q, items),
        }
        if args.rerank and any(w.startswith("Re-ranking is") for w in row["hybridWarnings"]):
            sys.exit(f"The API did not re-rank: {row['hybridWarnings']}")
        if graph and status == 200:
            row["graph"] = {"seeds": [{"key": s["key"], "how": s["how"], "matched": s["matched"]} for s in found["seeds"]],
                            "nodes": len(found["nodes"]), "edges": len(found["edges"]), "facts": len(found["facts"]),
                            "warnings": found["warnings"]}
        if not args.retrieval_only:
            started_ask = time.monotonic()
            ask_status, answer = api.ask(q["question"], setting, args.mode, args.rerank)
            row.update({"askStatus": ask_status, "askSeconds": round(time.monotonic() - started_ask, 1),
                        "answer": answer if ask_status == 200 else None, "askError": None if ask_status == 200 else answer,
                        "refused": ask_status == 200 and not answer["answerable"]})
            row["judgement"] = grade(q, ask_status, answer, judge)
        rows.append(row)
        with open(progress, "a", encoding="utf-8", newline="\n") as f:
            f.write(json.dumps(row, ensure_ascii=False) + "\n")
        verdict = (row.get("judgement") or {}).get("verdict", "")
        print(f"{q['id']}: recall@5={row['recallAt5']} {verdict} {row.get('askSeconds', '')}", flush=True)

    if args.resume and not args.keep_failures and any(degraded(r) or r.get("askStatus", 200) != 200 for r in rows):
        sys.exit("Some answers failed or used keyword-only search: run the same command again to repeat only those.")

    order = {q["id"]: i for i, q in enumerate(questions)}
    rows.sort(key=lambda r: order[r["id"]])
    meta = {
        "mode": args.mode, "setting": setting, "links": args.links if graph else None, "rerank": args.rerank,
        "retrievalOnly": args.retrieval_only,
        "startedAt": started.isoformat(timespec="seconds"), "finishedAt": datetime.now(timezone.utc).isoformat(timespec="seconds"),
        "commit": subprocess.run(["git", "rev-parse", "--short", "HEAD"], capture_output=True, text=True, cwd=ROOT).stdout.strip(),
        "judgeModel": JUDGE_MODEL if judge else None, "judgeCostUsd": round(judge.cost, 4) if judge else 0.0,
        "answerModel": next((r["answer"]["model"] for r in rows if r.get("answer") and r["answer"]["model"]), None),
    }
    summary = write_results(out, rows, meta)
    progress.unlink()
    keyword_only = summary["overall"]["vectorDegraded"]
    if keyword_only:
        print(f"WARNING: {keyword_only} of {len(rows)} questions fell back to keyword-only search (the embedding server was busy "
              "or down). These numbers do not measure hybrid search: run again when indexing has finished.")


def write_results(out, rows, meta):
    """raw.jsonl, summary.json, summary.md and, for graded answers, hand_check.csv."""
    summary = summarize(rows)
    with open(out / "raw.jsonl", "w", encoding="utf-8", newline="\n") as f:
        for row in rows:
            f.write(json.dumps(row, ensure_ascii=False) + "\n")
    (out / "summary.json").write_text(json.dumps({"meta": meta, **summary}, indent=2) + "\n", encoding="utf-8")
    (out / "summary.md").write_text(markdown(summary, meta), encoding="utf-8")
    if any(r.get("judgement") for r in rows):
        write_hand_check(rows, out / "hand_check.csv")
    print(markdown(summary, meta))
    return summary


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    commands = parser.add_subparsers(dest="command", required=True)
    run_parser = commands.add_parser("run", help="send the questions through the API")
    run_parser.add_argument("--setting", default="small", help="chunking setting: small or large")
    run_parser.add_argument("--retrieval-only", action="store_true", help="Recall@5 only: no /ask, no judge, no cost")
    run_parser.add_argument("--mode", default="rag", choices=["rag", "graph"], help="rag (hybrid search) or graph (GraphRAG)")
    run_parser.add_argument("--no-links", dest="links", action="store_false",
                            help="graph mode without the link edges (bonus C+); results in eval/results/graph-nolinks/")
    run_parser.add_argument("--rerank", action="store_true",
                            help="mode rag with the re-ranker (bonus A+, needs AI_RERANK_PROVIDER=Tei); results in eval/results/<setting>-rerank/")
    run_parser.add_argument("--no-judge", action="store_true",
                            help="ask for answers but do not call the paid judge; grade them later with apply-grades")
    run_parser.add_argument("--label", help="added to the results folder's name, e.g. local")
    run_parser.add_argument("--resume", action="store_true", help="continue an interrupted run")
    run_parser.add_argument("--keep-failures", action="store_true",
                            help="with --resume: finish even if some answers failed; they count as errors")
    grades_parser = commands.add_parser("apply-grades", help="add a reader's verdicts (grades.csv) to a --no-judge run")
    grades_parser.add_argument("folder")
    grades_parser.add_argument("--by", required=True, help="who graded the answers; shown in the summary")
    compare_parser = commands.add_parser("compare", help="two result folders side by side, per category")
    compare_parser.add_argument("a")
    compare_parser.add_argument("b")
    compare_parser.add_argument("--out", help="also write the table to this markdown file")
    agree_parser = commands.add_parser("agreement", help="judge vs human agreement on a filled-in hand_check.csv")
    agree_parser.add_argument("csv")
    args = parser.parse_args(argv)
    if args.command == "run":
        run(args)
    elif args.command == "compare":
        table = compare(args.a, args.b)
        print(table)
        if args.out:
            Path(args.out).write_text(table, encoding="utf-8")
    elif args.command == "apply-grades":
        apply_grades(args.folder, args.by)
    else:
        print(json.dumps(agreement(args.csv), indent=2))


if __name__ == "__main__":
    main()
