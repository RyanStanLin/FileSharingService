import runpy
import unittest
from pathlib import Path


next_tag = runpy.run_path(str(Path(__file__).resolve().parents[1] / "scripts" / "reserve-macos-version.py"))["next_tag"]


def tag(name, sha="other", kind="commit"):
    return {"ref": f"refs/tags/{name}", "object": {"sha": sha, "type": kind, "url": "https://api.github.com/"}}


class ReleaseVersion(unittest.TestCase):
    def test_sequence_begins_at_one_each_day_and_ignores_legacy_tags(self):
        self.assertEqual(next_tag([tag("v0.5.16"), tag("v20260326.42")], "head", "20260327"), ("v20260327.1", True))

    def test_uses_numeric_maximum_for_same_day_including_reserved_tags(self):
        refs = [tag("v20260327.2"), tag("v20260327.10", kind="tag"), tag("v20260326.99"), tag("v20260327.07")]
        self.assertEqual(next_tag(refs, "head", "20260327"), ("v20260327.11", True))

    def test_retries_reuse_commit_tag_after_midnight(self):
        refs = [tag("v20260327.2", "head"), tag("v20260328.3")]
        self.assertEqual(next_tag(refs, "head", "20260328"), ("v20260327.2", False))

    def test_rejects_ambiguous_commit_tags(self):
        with self.assertRaises(ValueError):
            next_tag([tag("v20260327.2", "head"), tag("v20260328.3", "head")], "head", "20260328")


if __name__ == "__main__":
    unittest.main(verbosity=2)
