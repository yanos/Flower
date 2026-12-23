#!/usr/bin/env python3
"""Reruns the jobs GitHub cancelled because it had no machine for them.

Usage: scripts/rerun-jobs-without-machine.py [--dry-run]

Run every hour by .github/workflows/rerun.yml. Only the newest Tests run of
each branch or tag is touched: runs of one ref share a concurrency group, so
rerunning an older one would cancel the newer. A run in which anything failed
for another reason is left alone, and so is one more than a day old.
"""

from datetime import datetime, timedelta, timezone
import json
import os
import subprocess
import sys

MAX_AGE = timedelta(hours=24)
NO_MACHINE = "The job was not acquired by Runner"


def candidates(runs, now):
    """The newest run of each ref, if it did not pass and is recent."""
    newest = {}
    for run in runs:
        ref = run["head_branch"]
        if ref not in newest or run["created_at"] > newest[ref]["created_at"]:
            newest[ref] = run

    return [
        run for run in newest.values()
        if run["status"] == "completed" and run["conclusion"] in ("failure", "cancelled")
        and now - datetime.fromisoformat(run["created_at"].replace("Z", "+00:00")) <= MAX_AGE
    ]


def only_lacked_machines(jobs, messages_of):
    """Whether every job that did not pass was cancelled for lack of a machine."""
    stopped = [job for job in jobs if job["conclusion"] not in ("success", "skipped")]
    return bool(stopped) and all(
        job["conclusion"] == "cancelled" and not job["runner_id"]
        and any(NO_MACHINE in message for message in messages_of(job))
        for job in stopped)


def gh(*args):
    result = subprocess.run(["gh", "api", *args], check=True, stdout=subprocess.PIPE, text=True)
    return json.loads(result.stdout) if result.stdout.strip() else None


def main(dry_run):
    repo = f"repos/{os.environ.get('GITHUB_REPOSITORY', 'yanos/Flower')}"

    def messages_of(job):
        return [a["message"] or "" for a in gh(f"{repo}/check-runs/{job['id']}/annotations")]

    runs = gh(f"{repo}/actions/workflows/tests.yml/runs?per_page=100")["workflow_runs"]
    for run in candidates(runs, datetime.now(timezone.utc)):
        name = f"{run['head_branch']} {run['head_sha'][:8]}, attempt {run['run_attempt']}: {run['html_url']}"
        jobs = gh(f"{repo}/actions/runs/{run['id']}/jobs?per_page=100")["jobs"]
        if not only_lacked_machines(jobs, messages_of):
            print(f"Left alone, something else failed: {name}")
        elif dry_run:
            print(f"Would rerun: {name}")
        else:
            gh("--method", "POST", f"{repo}/actions/runs/{run['id']}/rerun-failed-jobs")
            print(f"Rerunning: {name}")


if __name__ == "__main__":
    main("--dry-run" in sys.argv[1:])
