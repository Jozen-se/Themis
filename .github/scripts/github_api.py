"""The few GitHub API calls of the merge controls (MC-1, MC-2), through the gh CLI and the workflow's GITHUB_TOKEN.

Standard library only. The self-tests (test_merge_controls.py) replace this class with one that answers from fixtures.
"""

import json
import os
import subprocess

STATUS_AUTHOR = "github-actions[bot]"  # who sets a status through GITHUB_TOKEN


class GitHub:
    def __init__(self, repository):
        self.repository = repository

    def get(self, path):
        return self._call([f"repos/{self.repository}/{path}"])

    def get_all(self, path):
        """Every page of a list."""
        items, page, joiner = [], 1, "&" if "?" in path else "?"
        while True:
            batch = self.get(f"{path}{joiner}per_page=100&page={page}")
            items += batch
            if len(batch) < 100:
                return items
            page += 1

    def send(self, method, path, **fields):
        return self._call(["--method", method, f"repos/{self.repository}/{path}", "--input", "-"], json.dumps(fields))

    @staticmethod
    def _call(arguments, body=None):
        result = subprocess.run(["gh", "api", *arguments], input=body, capture_output=True, text=True, check=False)
        if result.returncode != 0:
            raise RuntimeError(f"gh api {' '.join(arguments)} failed: {result.stderr.strip()}")
        return json.loads(result.stdout) if result.stdout.strip() else None


def set_status(api, sha, context, state, description):
    """Sets the commit status unless the newest one of the context already says so (GitHub keeps at most 1,000 per context)."""
    description = description if len(description) <= 140 else description[:137] + "..."
    newest = next((status for status in api.get_all(f"commits/{sha}/statuses") if status["context"] == context), None)
    if newest and newest["creator"]["login"] == STATUS_AUTHOR and (newest["state"], newest["description"]) == (state, description):
        print(f"{context} on {sha}: unchanged, {state}: {description}")
        return
    run = os.environ.get("GITHUB_RUN_ID")
    link = {"target_url": f"https://github.com/{api.repository}/actions/runs/{run}"} if run else {}
    api.send("POST", f"statuses/{sha}", state=state, context=context, description=description, **link)
    print(f"{context} on {sha}: {state}: {description}")


def for_every_open_pull_request(api, evaluate):
    """Runs evaluate on every open pull request; one that fails does not stop the others. Returns the exit code."""
    failed = 0
    for pull in api.get_all("pulls?state=open"):
        try:
            evaluate(api, pull)
        except Exception as error:  # reported per pull request; its status stays as it was or missing, and a missing one blocks
            print(f"::error title=Merge controls::Pull request {pull['number']}: {error}")
            failed = 1
    return failed
