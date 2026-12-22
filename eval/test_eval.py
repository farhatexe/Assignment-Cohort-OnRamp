"""Tests for the questions file, its checker and the evaluation runner (no API, no model calls).

    python -m unittest discover -s eval -v
"""
import contextlib
import copy
import csv
import io
import json
import tempfile
import unittest
from pathlib import Path
from types import SimpleNamespace
from unittest import mock

import check_questions
import run_eval

QUESTIONS = json.loads((Path(__file__).parent / "questions.json").read_text(encoding="utf-8"))["questions"]
PAGES = check_questions.load_pages()


class QuestionsFileTests(unittest.TestCase):
    def test_every_question_is_checked_against_the_crawled_pages(self):
        self.assertEqual([], check_questions.check(QUESTIONS, PAGES))

    def test_checker_catches_a_quote_that_is_not_on_the_page(self):
        broken = copy.deepcopy(QUESTIONS)
        broken[0]["evidence"][0]["quote"] = "CSC999H1"
        self.assertTrue(any("quote not on" in p for p in check_questions.check(broken, PAGES)))

    def test_checker_catches_wrong_counts_and_a_multi_source_question_with_one_site(self):
        broken = copy.deepcopy(QUESTIONS)
        ms = next(q for q in broken if q["category"] == "multi_source")
        ms["evidence"] = ms["evidence"][:1]
        ms["expectedUrls"] = [ms["evidence"][0]["url"]]
        problems = check_questions.check(broken[:-1], PAGES)
        self.assertTrue(any("expected 30" in p for p in problems))
        self.assertTrue(any("two sites" in p for p in problems))

    def test_checker_catches_a_missing_fact_that_is_on_a_page_about_the_subject(self):
        broken = copy.deepcopy(QUESTIONS)
        un = next(q for q in broken if q["id"] == "un02")
        un["mustNotAppear"] = ["Introduction to Machine Learning"]
        self.assertTrue(any("appears on a page about CSC311H1" in p for p in check_questions.check(broken, PAGES)))


class FakeClient:
    """Stands in for anthropic.Anthropic(): records the request and returns a fixed verdict."""

    def __init__(self, text='{"verdict": "correct", "reason": "Same facts."}', stop_reason="end_turn"):
        self.requests = []
        self.reply = SimpleNamespace(
            content=[SimpleNamespace(type="text", text=text)], stop_reason=stop_reason, model=run_eval.JUDGE_MODEL,
            usage=SimpleNamespace(input_tokens=1000, output_tokens=100))
        self.beta = SimpleNamespace(messages=SimpleNamespace(create=self._create))

    def _create(self, **kwargs):
        self.requests.append(kwargs)
        return self.reply


class RunnerTests(unittest.TestCase):
    QUESTION = {"id": "x", "question": "Q?", "expectedAnswer": "A.", "expectedUrls": ["https://a/1"], "answerable": True}
    UNANSWERABLE = {**QUESTION, "expectedUrls": [], "answerable": False}

    def test_recall_at_5_looks_at_the_top_five_chunks_only(self):
        items = [{"url": f"https://a/{i}"} for i in [9, 8, 7, 6, 5, 1]]
        self.assertEqual(0, run_eval.recall_at_5(self.QUESTION, items))
        self.assertEqual(1, run_eval.recall_at_5(self.QUESTION, items[-1:] + items))
        self.assertIsNone(run_eval.recall_at_5(self.UNANSWERABLE, items))

    def test_complete_at_5_needs_every_expected_page(self):
        question = {"answerable": True, "expectedUrls": ["https://a/1", "https://a/2"]}
        self.assertEqual(0, run_eval.complete_at_5(question, [{"url": "https://a/1"}, {"url": "https://a/3"}]))
        self.assertEqual(1, run_eval.complete_at_5(question, [{"url": "https://a/2"}, {"url": "https://a/1"}]))
        self.assertIsNone(run_eval.complete_at_5(self.UNANSWERABLE, []))

    def test_refusals_and_errors_are_graded_without_the_judge(self):
        judge = run_eval.Judge(FakeClient())
        refused = {"answerable": False, "text": "The sources do not say."}
        answered = {"answerable": True, "text": "A. [1]"}
        self.assertEqual("correct", run_eval.grade(self.UNANSWERABLE, 200, refused, judge)["verdict"])
        self.assertEqual("incorrect", run_eval.grade(self.UNANSWERABLE, 200, answered, judge)["verdict"])
        self.assertEqual("incorrect", run_eval.grade(self.QUESTION, 200, refused, judge)["verdict"])
        self.assertEqual("error", run_eval.grade(self.QUESTION, 503, None, judge)["verdict"])
        self.assertEqual([], judge.client.requests)

    def test_without_a_judge_rules_still_grade_and_a_readers_verdicts_are_added_later(self):
        def row(i, question, answer):
            return {"id": i, "category": "single_fact" if question["answerable"] else "unanswerable", "recallAt5": None, "hybridWarnings": [],
                    **{k: question[k] for k in ("question", "expectedAnswer", "answerable")}, "askStatus": 200, "answer": answer,
                    "refused": not answer["answerable"], "judgement": run_eval.grade(question, 200, answer, None)}

        rows = [row("a", self.QUESTION, {"answerable": True, "text": "A. [1]"}), row("b", self.UNANSWERABLE, {"answerable": False, "text": "No."})]
        self.assertEqual([None, "correct"], [(r["judgement"] or {}).get("verdict") for r in rows])
        meta = {"mode": "rag", "setting": "small", "retrievalOnly": False, "finishedAt": "t", "commit": "c", "judgeModel": None,
                "judgeCostUsd": 0.0, "answerModel": "small-model"}
        with tempfile.TemporaryDirectory() as tmp, contextlib.redirect_stdout(io.StringIO()):
            out = Path(tmp)
            self.assertEqual(1, run_eval.write_results(out, rows, meta)["ungraded"])
            self.assertIn("1 answers are not graded yet", (out / "summary.md").read_text(encoding="utf-8"))

            (out / "grades.csv").write_text("id,verdict,reason\na,partially_correct,Half.\n", encoding="utf-8")
            run_eval.apply_grades(out, "a reader")

            summary = json.loads((out / "summary.json").read_text(encoding="utf-8"))
            self.assertEqual((0, 1.0, 1.0), (summary["ungraded"], summary["byCategory"]["single_fact"]["partiallyCorrect"], summary["overall"]["refusalRate"]))
            self.assertIn("Answers: small-model. Graded by: a reader.", (out / "summary.md").read_text(encoding="utf-8"))
            (out / "grades.csv").write_text("id,verdict,reason\n", encoding="utf-8")
            with self.assertRaises(SystemExit):
                run_eval.apply_grades(out, "a reader")  # an answer without a verdict

    def test_judge_sends_structured_output_request_and_counts_cost(self):
        client = FakeClient()
        judge = run_eval.Judge(client)

        result = run_eval.grade(self.QUESTION, 200, {"answerable": True, "text": "A. [1]"}, judge)

        self.assertEqual("correct", result["verdict"])
        request = client.requests[0]
        self.assertEqual("claude-opus-5-5", request["model"])
        self.assertEqual("default", request["fallbacks"])
        self.assertEqual("json_schema", request["output_config"]["format"]["type"])
        self.assertIn("Expected answer: A.", request["messages"][0]["content"])
        self.assertAlmostEqual((1000 * 4 + 100 * 20) / 1_000_000, judge.cost)

    def test_judge_refusal_counts_as_incorrect(self):
        judge = run_eval.Judge(FakeClient(text="", stop_reason="refusal"))
        self.assertEqual("incorrect", judge.grade("Q?", "A.", "B.")["verdict"])

    def test_summary_per_category(self):
        def row(cat, answerable, recall, verdict, refused, warnings=()):
            return {"category": cat, "answerable": answerable, "recallAt5": recall, "refused": refused,
                    "judgement": {"verdict": verdict}, "hybridWarnings": list(warnings)}

        rows = [row("single_fact", True, 1, "correct", False), row("single_fact", True, 0, "partially_correct", False),
                row("single_fact", True, 1, "incorrect", True, ["slow"]),
                row("unanswerable", False, None, "correct", True), row("unanswerable", False, None, "incorrect", False)]

        s = run_eval.summarize(rows)

        sf, un = s["byCategory"]["single_fact"], s["byCategory"]["unanswerable"]
        self.assertEqual((0.667, 0.333, 0.333, 1, 1), (sf["recallAt5"], sf["correct"], sf["partiallyCorrect"], sf["falseRefusals"], sf["vectorDegraded"]))
        self.assertEqual((None, 0.5), (un["recallAt5"], un["refusalRate"]))
        self.assertEqual(5, s["overall"]["questions"])
        self.assertIn("| single_fact | 3 | 67% | - | 33% | 33% | - | 0 | 1 |",
                      run_eval.markdown(s, {"setting": "small", "retrievalOnly": False, "finishedAt": "t", "commit": "c", "judgeModel": "m", "judgeCostUsd": 0.1}))

    def test_an_interrupted_run_keeps_its_answers_and_asks_only_the_rest(self):
        """The whole run command against a fake API: a crash, then a failed answer, then a complete run."""
        asked = []
        plan = {"crash_at": "ms01", "fail": "sf02"}
        ids = {q["question"]: q["id"] for q in QUESTIONS}

        class FakeApi:
            def __init__(self, *_):
                pass

            def hybrid(self, *_, **__):
                return 200, {"items": [], "warnings": []}

            def ask(self, question, *_):
                asked.append(ids[question])
                if ids[question] == plan["crash_at"]:
                    raise ConnectionError("Docker stopped")
                if ids[question] == plan["fail"]:
                    return 503, {"title": "The answer model is unavailable"}
                return 200, {"answerable": True, "text": "A. [1]", "warnings": [], "model": "small-model"}

        command = ["run", "--no-judge", "--label", "local", "--resume"]
        with tempfile.TemporaryDirectory() as tmp, mock.patch.object(run_eval, "Api", FakeApi), mock.patch.object(run_eval, "ROOT", Path(tmp)), \
                mock.patch.dict("os.environ", {"SCRAPER_PASSWORD": "x"}), contextlib.redirect_stdout(io.StringIO()):
            (Path(tmp) / "eval").mkdir()
            (Path(tmp) / "eval" / "questions.json").write_text(json.dumps({"questions": QUESTIONS}), encoding="utf-8")
            out = Path(tmp) / "eval" / "results" / "small-local"
            with self.assertRaises(ConnectionError):
                run_eval.main(command)
            before = len(asked) - 1  # every answer before the crash; one of them failed

            asked.clear()
            plan["crash_at"] = None
            with self.assertRaises(SystemExit):
                run_eval.main(command)  # sf02 failed again: not finished
            self.assertEqual(len(QUESTIONS) - (before - 1), len(asked))
            self.assertFalse((out / "summary.json").exists())

            asked.clear()
            run_eval.main([*command, "--keep-failures"])  # the last try: asks sf02 only and records the error
            self.assertEqual(["sf02"], asked)
            rows = [json.loads(line) for line in (out / "raw.jsonl").read_text(encoding="utf-8").splitlines()]
            self.assertEqual([q["id"] for q in QUESTIONS], [r["id"] for r in rows])
            self.assertEqual(1, json.loads((out / "summary.json").read_text(encoding="utf-8"))["overall"]["errors"])
            self.assertFalse((out / "progress.jsonl").exists())

    def test_an_answer_built_from_keyword_only_search_counts_as_degraded(self):
        row = {"hybridWarnings": [], "answer": {"warnings": ["Vector search is unavailable (slow); these are keyword results only."]}}
        self.assertTrue(run_eval.degraded(row))
        self.assertFalse(run_eval.degraded({"hybridWarnings": [], "answer": {"warnings": ["No claim had a valid citation, so the answer was withheld."]}}))
        self.assertFalse(run_eval.degraded({"hybridWarnings": [], "answer": None}))

    def test_agreement_on_the_hand_checked_answers(self):
        with tempfile.TemporaryDirectory() as tmp:
            path = Path(tmp) / "hand_check.csv"
            with open(path, "w", encoding="utf-8", newline="") as f:
                writer = csv.writer(f)
                writer.writerow(["id", "question", "expected_answer", "system_answer", "judge_verdict", "human_verdict"])
                writer.writerows([["a", "", "", "", "correct", "correct"], ["b", "", "", "", "correct", "incorrect"], ["c", "", "", "", "incorrect", ""]])

            self.assertEqual({"checked": 2, "agree": 1, "agreement": 0.5, "disagreements": ["b"]}, run_eval.agreement(path))


    def test_compare_puts_two_runs_side_by_side_and_lists_the_questions_that_differ(self):
        def write(folder, mode, rows):
            folder.mkdir()
            meta = {"mode": mode, "setting": "small", "retrievalOnly": True, "finishedAt": "t", "commit": "c"}
            (folder / "summary.json").write_text(json.dumps({"meta": meta}), encoding="utf-8")
            (folder / "raw.jsonl").write_text("\n".join(json.dumps(r) for r in rows), encoding="utf-8")

        def row(i, cat, recall):
            return {"id": i, "category": cat, "answerable": True, "recallAt5": recall, "completeAt5": recall, "hybridWarnings": []}

        with tempfile.TemporaryDirectory() as tmp:
            write(Path(tmp) / "rag", "rag", [row("mh01", "multi_hop", 0), row("sf01", "single_fact", 1)])
            write(Path(tmp) / "graph", "graph", [row("mh01", "multi_hop", 1), row("sf01", "single_fact", 1)])

            table = run_eval.compare(Path(tmp) / "rag", Path(tmp) / "graph")

        self.assertIn("# RAG (small) vs GraphRAG", table)
        self.assertIn("| multi_hop | 1 | 0% | 100% | 0% | 100% |", table)
        self.assertIn("| mh01 | multi_hop | 0 | 1 | 0 | 1 |", table)
        self.assertNotIn("| sf01 |", table)


if __name__ == "__main__":
    unittest.main()
