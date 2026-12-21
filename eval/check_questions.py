"""Checks eval/questions.json against the crawled pages in samples/*.jsonl.

Every evidence quote must appear on its page (spacing and zero-width characters ignored), the
category counts must match the spec, and for an unanswerable question, no crawled page that
mentions its subject (for example "STA257H1") may contain the text it says is missing. Prints one line per problem; exits 1 if there are any.

    python eval/check_questions.py
"""
import json
import re
import sys
from collections import Counter
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
SITES = ["csu-catalog", "mit-ocw", "uoft-artsci"]
COUNTS = {"single_fact": 10, "multi_source": 6, "multi_hop": 8, "listing": 2, "unanswerable": 4}
FIELDS = ["id", "category", "question", "expectedAnswer", "expectedUrls", "answerable", "evidence"]


def normalize(text):
    return re.sub(r"\s+", " ", text.replace("\u200b", "").replace("\u00a0", " ")).strip()


def page_text(doc):
    parts = [doc.get("title") or ""]
    for block in doc["blocks"]:
        parts.extend(block.get("items") or [block.get("text", "")])
    return normalize("\n".join(parts))


def load_pages():
    pages = {}
    for site in SITES:
        with open(ROOT / "samples" / f"{site}.jsonl", encoding="utf-8") as f:
            for line in f:
                doc = json.loads(line)
                pages[doc["url"]] = (site, page_text(doc))
    return pages


def check(questions, pages):
    problems = []
    ids = [q.get("id") for q in questions]
    if len(questions) != 30:
        problems.append(f"expected 30 questions, found {len(questions)}")
    for dup in [i for i, n in Counter(ids).items() if n > 1]:
        problems.append(f"duplicate id {dup}")
    counts = Counter(q.get("category") for q in questions)
    if counts != Counter(COUNTS):
        problems.append(f"category counts {dict(counts)} differ from {COUNTS}")

    for q in questions:
        qid = q.get("id", "?")
        missing = [f for f in FIELDS if f not in q or q[f] in ("", None)]
        if missing:
            problems.append(f"{qid}: missing {missing}")
            continue
        for e in q["evidence"]:
            if e["url"] not in pages:
                problems.append(f"{qid}: {e['url']} is not a crawled page")
            elif normalize(e["quote"]) not in pages[e["url"]][1]:
                problems.append(f"{qid}: quote not on {e['url']}: {e['quote']!r}")
        evidence_urls = {e["url"] for e in q["evidence"]}
        if not set(q["expectedUrls"]) <= evidence_urls:
            problems.append(f"{qid}: an expected URL has no evidence quote")
        if q["answerable"] != (q["category"] != "unanswerable"):
            problems.append(f"{qid}: answerable must be false exactly for unanswerable questions")
        if q["answerable"] and not q["expectedUrls"]:
            problems.append(f"{qid}: an answerable question needs expected URLs")
        if q["category"] == "multi_source":
            sites = {pages[u][0] for u in q["expectedUrls"] if u in pages}
            if len(sites) < 2:
                problems.append(f"{qid}: a multi-source question needs pages from two sites")
        if q["category"] == "unanswerable":
            if q["expectedUrls"]:
                problems.append(f"{qid}: an unanswerable question has no expected URLs")
            if not q.get("mustNotAppear"):
                problems.append(f"{qid}: list the missing facts in mustNotAppear")
            subject = q.get("subject", "")
            about = [(u, text) for u, (_, text) in pages.items() if subject and subject in text]
            if not about:
                problems.append(f"{qid}: no crawled page mentions the subject {subject!r}")
            for term in q.get("mustNotAppear", []):
                term = normalize(term)
                pattern = re.compile(r"(?<!\w)" + re.escape(term) + (r"(?!\w)" if term[-1].isalnum() else ""), re.IGNORECASE)
                found = [u for u, text in about if pattern.search(text)]
                if found:
                    problems.append(f"{qid}: {term!r} appears on a page about {subject}: {found[:3]}")
    return problems


def main():
    questions = json.loads((ROOT / "eval" / "questions.json").read_text(encoding="utf-8"))["questions"]
    problems = check(questions, load_pages())
    for p in problems:
        print(p)
    print(f"{len(questions)} questions, {len(problems)} problems")
    return 1 if problems else 0


if __name__ == "__main__":
    sys.exit(main())
