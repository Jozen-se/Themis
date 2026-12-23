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


def log(text):
    """Prints one line. A path or an error may hold a newline, which could forge a workflow command of the runner."""
    print("".join(character if character.isprintable() else "?" for character in text))


def set_status(api, sha, context, state, description):
    """Sets the commit status unless the newest one of the context already says so (GitHub keeps at most 1,000 per context)."""
    description = description if len(description) <= 140 else description[:137] + "..."
    newest = next((status for status in api.get_all(f"commits/{sha}/statuses") if status["context"] == context), None)
    if newest and newest["creator"]["login"] == STATUS_AUTHOR and (newest["state"], newest["description"]) == (state, description):
        log(f"{context} on {sha}: unchanged, {state}: {description}")
        return
    run = os.environ.get("GITHUB_RUN_ID")
    link = {"target_url": f"https://github.com/{api.repository}/actions/runs/{run}"} if run else {}
    api.send("POST", f"statuses/{sha}", state=state, context=context, description=description, **link)
    log(f"{context} on {sha}: {state}: {description}")


def for_every_open_pull_request(api, context, evaluate):
    """Runs evaluate on every open pull request; one that fails gets the status error and does not stop the others. Returns the exit code."""
    failed = 0
    for pull in api.get_all("pulls?state=open"):
        try:
            evaluate(api, pull)
        except Exception as error:
            log(f"::error title=Merge controls::Pull request {pull['number']}: {error}")
            failed = 1
            try:  # best effort, so that an earlier success does not stand
                set_status(api, pull["head"]["sha"], context, "error", "The check could not read what it needs; see the run")
            except Exception as second:
                log(f"::error title=Merge controls::Pull request {pull['number']}: the status could not be set to error: {second}")
    return failed
