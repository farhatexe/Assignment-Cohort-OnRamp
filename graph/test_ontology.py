"""Checks graph/ontology.json against the spec's limits, its own document and the crawled pages.

    python -m unittest discover -s graph -v
"""
import json
import re
import unittest
import urllib.parse
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
ONTOLOGY = json.loads((ROOT / "graph" / "ontology.json").read_text(encoding="utf-8"))
DOCUMENT = re.sub(r"\s+", " ", (ROOT / "graph" / "ontology.md").read_text(encoding="utf-8"))  # line wrapping ignored
CSU_HEADER = re.compile(r"^([A-Z]{2,4} \d{3}[A-Z0-9]{0,2}) .*Credits?: ")


def sample(site):
    with open(ROOT / "samples" / f"{site}.jsonl", encoding="utf-8") as f:
        return [json.loads(line) for line in f]


def mit_code(course_number):
    """MIT normalization: the number before the first '|', upper case, a note in brackets removed."""
    return re.sub(r"\s*\(.*\)$", "", course_number.split("|")[0].strip()).strip().upper()


class OntologyTests(unittest.TestCase):
    def test_sizes_are_within_the_spec(self):
        self.assertTrue(4 <= len(ONTOLOGY["nodeTypes"]) <= 8)
        self.assertTrue(5 <= len(ONTOLOGY["edgeTypes"]) <= 10)

    def test_every_edge_connects_declared_node_types(self):
        for name, edge in ONTOLOGY["edgeTypes"].items():
            self.assertIn(edge["from"], ONTOLOGY["nodeTypes"], name)
            self.assertIn(edge["to"], ONTOLOGY["nodeTypes"], name)

    def test_document_describes_every_type(self):
        for name in [*ONTOLOGY["nodeTypes"], *ONTOLOGY["edgeTypes"]]:
            self.assertIn(f"`{name}`", DOCUMENT, name)
        for topic in ONTOLOGY["topics"]:
            self.assertIn(topic, DOCUMENT, topic)

    def test_topics_are_the_crawled_mit_topic_pages(self):
        crawled = sorted(urllib.parse.parse_qs(urllib.parse.urlparse(d["url"]).query)["t"][0]
                         for d in sample("mit-ocw") if "/search" in d["url"])
        self.assertEqual(crawled, ONTOLOGY["topics"])

    def test_every_crawled_course_code_matches_its_institution_pattern(self):
        patterns = {k: re.compile(v["codePattern"]) for k, v in ONTOLOGY["institutions"].items()}
        codes = {
            "csu": [m.group(1) for d in sample("csu-catalog") for b in d["blocks"]
                    for t in (b.get("items") or [b.get("text", "")]) if (m := CSU_HEADER.match(t))],
            "uoft": [d["title"].split(":")[0] for d in sample("uoft-artsci") if "/course/" in d["url"]],
            "mit": [mit_code(d["fields"]["courseNumber"]) for d in sample("mit-ocw") if "courseNumber" in d.get("fields", {})],
        }
        self.assertEqual((7446, 443, 118), tuple(len(codes[k]) for k in ["csu", "uoft", "mit"]))
        for institution, values in codes.items():
            self.assertEqual([], [c for c in values if not patterns[institution].match(c)], institution)

    def test_patterns_reject_codes_from_another_institution_or_without_a_campus_suffix(self):
        patterns = {k: re.compile(v["codePattern"]) for k, v in ONTOLOGY["institutions"].items()}
        self.assertIsNone(patterns["uoft"].match("CSC207"))
        self.assertIsNone(patterns["uoft"].match("CS 320"))
        self.assertIsNone(patterns["csu"].match("CSC311H1"))
        self.assertIsNone(patterns["mit"].match("CS 320"))


if __name__ == "__main__":
    unittest.main()
