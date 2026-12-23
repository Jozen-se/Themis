"""The commit status "Main is green" and the alert about a failing run on main (MC-2, D-59).

  main_is_green.py status                    sets the status on the head of every open pull request
  main_is_green.py alert <workflow> <conclusion> <run url>
                                             opens, extends or closes the issue about a workflow that fails on main

The status is the CI run of the commit at the tip of main: success, pending while it has not completed, failure when it
failed or was cancelled. A pull request with the label repairs-main passes regardless. The label has no actor check, since
every session acts through the owner's account: it is a convention, like api-breaking. Re-running a randomly failing run
turns the status green without a fix; the stored failures of MC-3 are what keeps such a failure. A commit on main that starts
no CI run (a [skip ci] message) starts no status either: the older state stands until the next event, then pending. Run from main only, by
.github/workflows/main-is-green.yml.
"""

import os
import sys

from github_api import STATUS_AUTHOR, GitHub, for_every_open_pull_request, log, set_status

CONTEXT = "Main is green"
REPAIR_LABEL = "repairs-main"


def state_of_main(api):
    """(state, description) of the newest CI run of the commit at the tip of main."""
    tip = api.get("git/ref/heads/main")["object"]["sha"]
    runs = api.get(f"actions/workflows/ci.yml/runs?branch=main&head_sha={tip}&per_page=100")["workflow_runs"]
    # A pull request from a fork's branch named main would also match the branch filter.
    runs = [run for run in runs if run["event"] in ("push", "workflow_dispatch")]
    if not runs:
        return "pending", f"No CI run yet for main at {tip[:12]}"
    newest = max(runs, key=lambda run: run["run_number"])
    if newest["status"] != "completed":
        return "pending", f"CI on main at {tip[:12]} has not completed"
    if newest["conclusion"] == "success":
        return "success", f"CI on main at {tip[:12]} succeeded"
    return "failure", f"CI on main at {tip[:12]}: {newest['conclusion']}"


def set_main_is_green(api):
    unread = 0
    try:
        main_state, main_description = state_of_main(api)
    except Exception as error:  # an earlier success must not stand
        log(f"::error title=Merge controls::The state of main: {error}")
        main_state, main_description, unread = "error", "The state of main could not be read; see the run", 1

    def evaluate(_, pull):
        state, description = main_state, main_description
        if state != "success" and any(label["name"] == REPAIR_LABEL for label in pull["labels"]):
            state, description = "success", f"Label {REPAIR_LABEL}: passes regardless. {main_description}"
        set_status(api, pull["head"]["sha"], CONTEXT, state, description)

    return for_every_open_pull_request(api, CONTEXT, evaluate) or unread


def alert(api, workflow, conclusion, url):
    title = f"{workflow} fails on main"
    # The issues list holds pull requests too; only this workflow's own issue counts.
    issue = next((entry for entry in api.get_all("issues?state=open") if entry["title"] == title and entry["user"]["login"] == STATUS_AUTHOR), None)
    if conclusion == "success":
        if issue:
            api.send("POST", f"issues/{issue['number']}/comments", body=f"The next run passed: {url}")
            api.send("PATCH", f"issues/{issue['number']}", state="closed", state_reason="completed")
            print(f"Closed issue {issue['number']}.")
    elif conclusion in ("failure", "timed_out", "startup_failure"):
        if issue:
            api.send("POST", f"issues/{issue['number']}/comments", body=f"Failed again ({conclusion}): {url}")
            print(f"Commented on issue {issue['number']}.")
        else:
            body = f"{url} ended with {conclusion}.\n\nThis issue closes itself when the next run of the workflow on main passes. Keep a failing random sequence as a stored list (MC-3) before re-running."
            print(f"Opened issue {api.send('POST', 'issues', title=title, body=body)['number']}.")
    else:
        print(f"{conclusion}: nothing to report.")


if __name__ == "__main__":
    github = GitHub(os.environ["GITHUB_REPOSITORY"])
    if sys.argv[1:] == ["status"]:
        sys.exit(set_main_is_green(github))
    if len(sys.argv) == 5 and sys.argv[1] == "alert":
        alert(github, *sys.argv[2:])
    else:
        sys.exit("usage: main_is_green.py status | alert <workflow> <conclusion> <run url>")
