#!/usr/bin/env python3
"""Which runs are rerun for lack of a machine, and which are left alone."""
from datetime import datetime, timezone
import importlib.util
from pathlib import Path

spec = importlib.util.spec_from_file_location("rerun", Path(__file__).with_name("rerun-jobs-without-machine.py"))
rerun = importlib.util.module_from_spec(spec)
spec.loader.exec_module(rerun)

now = datetime(2026, 12, 23, 20, 0, tzinfo=timezone.utc)


def run(id, ref="master", created="2026-12-23T18:00:00Z", status="completed", conclusion="failure"):
    return {"id": id, "head_branch": ref, "created_at": created, "status": status, "conclusion": conclusion}


def picked(*runs):
    return [r["id"] for r in rerun.candidates(runs, now)]


assert picked(run(1)) == [1]
assert picked(run(1, conclusion="success")) == []
assert picked(run(1, created="2026-12-22T19:00:00Z")) == []
# An older run would cancel the newer one, whatever became of that.
newer = "2026-12-23T19:00:00Z"
assert picked(run(1), run(2, created=newer, status="in_progress", conclusion=None)) == []
assert picked(run(1), run(2, created=newer, conclusion="success")) == []
assert picked(run(1), run(2, created=newer)) == [2]
assert picked(run(1), run(2, ref="v1.0.0", created=newer)) == [1, 2]


def job(conclusion, runner=0, message=""):
    return {"conclusion": conclusion, "runner_id": runner, "message": message}


def lacked(*jobs):
    return rerun.only_lacked_machines(jobs, lambda j: [j["message"]])


no_machine = job("cancelled", message="The job was not acquired by Runner of type hosted even after multiple attempts")
passed, skipped, failed = job("success", 7), job("skipped", None), job("failure", 7)
assert lacked(passed, no_machine, skipped)
assert not lacked(passed, no_machine, failed)
assert not lacked(passed, skipped)
# Cancelled by hand or by a newer push, before and after it had a machine.
assert not lacked(no_machine, job("cancelled", message="The run was canceled by @someone."))
assert not lacked(job("cancelled", 7, "The operation was canceled."))
print("Rerunning jobs without a machine passed")
