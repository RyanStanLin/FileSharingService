import json
import os
import re
import subprocess
from datetime import datetime
from zoneinfo import ZoneInfo


VERSION_REF = re.compile(r"refs/tags/v([0-9]{8})\.([1-9][0-9]*)")


def next_tag(references, commit, day):
    latest_build = 0
    existing = []
    for reference in references:
        match = VERSION_REF.fullmatch(reference["ref"])
        if match is None:
            continue
        date, number = match.groups()
        if date == day:
            latest_build = max(latest_build, int(number))
        target = reference["object"]
        if target["type"] == "commit" and target["sha"] == commit:
            existing.append(reference["ref"].removeprefix("refs/tags/"))
    if len(existing) > 1:
        raise ValueError("More than one calendar release tag points at this commit.")
    return (existing[0], False) if existing else (f"v{day}.{latest_build + 1}", True)


def github(*args):
    return subprocess.check_output(["gh", "api", *args], text=True)


def main():
    repo = "repos/" + os.environ["GITHUB_REPOSITORY"]
    commit = os.environ["GITHUB_SHA"]
    refs = json.loads(github(repo + "/git/matching-refs/tags/v"))
    # The workflow queues releases through publication so concurrent runs cannot reuse a sequence.
    day = datetime.now(ZoneInfo("Asia/Taipei")).strftime("%Y%m%d")
    tag, allocate = next_tag(refs, commit, day)
    if allocate:
        github(repo + "/git/refs", "-X", "POST", "-f", f"ref=refs/tags/{tag}", "-f", f"sha={commit}")
    with open(os.environ["GITHUB_OUTPUT"], "a", encoding="utf-8") as outputs:
        print(f"tag={tag}", file=outputs)


if __name__ == "__main__":
    main()
