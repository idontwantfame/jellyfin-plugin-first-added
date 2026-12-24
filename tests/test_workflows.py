"""Keep the supply-chain rules of the GitHub workflows."""
from pathlib import Path
import re
import unittest

WORKFLOWS = Path(__file__).resolve().parents[1] / ".github/workflows"


def jobs(text):
    """Split a workflow into its jobs, without a YAML parser."""
    parts = re.split(r"^  ([\w-]+):\n", text.split("\njobs:\n")[1], flags=re.MULTILINE)
    return dict(zip(parts[1::2], parts[2::2]))


class WorkflowTests(unittest.TestCase):
    def setUp(self):
        self.workflows = {path.name: path.read_text() for path in sorted(WORKFLOWS.glob("*.yml"))}
        self.assertIn("release.yml", self.workflows)

    def test_actions_are_pinned_to_commits(self):
        for name, text in self.workflows.items():
            for action in re.findall(r"uses:\s*(.+)", text):
                with self.subTest(name, action=action):
                    self.assertRegex(action, r"^[\w./-]+@[0-9a-f]{40} # v\d+\.\d+\.\d+$")

    def test_every_job_has_a_time_limit(self):
        for name, text in self.workflows.items():
            for job, body in jobs(text).items():
                with self.subTest(name, job=job):
                    self.assertRegex(body, r"timeout-minutes: \d+")

    def test_packages_are_restored_from_the_lock_file(self):
        for name, text in self.workflows.items():
            with self.subTest(name):
                self.assertIn("dotnet restore Jellyfin.Plugin.FirstAdded.Tests --locked-mode", text)
                for command in re.findall(r"dotnet build .*", text):
                    self.assertIn("--no-restore", command)

    def test_write_access_never_meets_repository_code(self):
        for name, text in self.workflows.items():
            self.assertRegex(text.split("\njobs:\n")[0], r"\npermissions:\n  contents: read(\n|$)", name)
            for job, body in jobs(text).items():
                if not re.search(r":\s*write\b", body):
                    continue
                with self.subTest(name, job=job):
                    self.assertNotRegex(body, r"actions/checkout|\bdotnet\b|\bpython3?\b|\bnode\b")


if __name__ == "__main__":
    unittest.main()
