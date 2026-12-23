"""The review tier of a pull request from the files it changes (D-59), the one place that rule is written down in code.

Used by review_verdict.py (MC-1) and meant for the Dependency update scope job of RR-143, which has the same question.
A pull request is light tier when
- every path it touches, the old path of a rename included, is under docs/ or is README.md, and none is a CLAUDE.md,
  REVIEW.md, SECURITY.md or CODEOWNERS file (GitHub also reads the last two from docs/); or
- it is a patch or minor dependency update: it changes only package versions (VERSION_FILES) and lock files, at least one
  version, every one upwards within its major version. The content decides, never the author, whom a committer chooses.
Everything else is full tier, and so is whatever cannot be read for certain (a file without a patch, a pre-release version).
"""

import re

PROTECTED_NAMES = {"claude.md", "review.md", "security.md", "codeowners"}
VERSION_FILES = {
    "Directory.Packages.props": re.compile(r'^\s*<PackageVersion Include="(?P<name>[^"]+)" Version="(?P<version>[^"]+)" />\s*$'),
    ".config/dotnet-tools.json": re.compile(r'^\s*(?P<name>"version"): "(?P<version>[^"]+)",\s*$'),
}
VERSION = re.compile(r"\d+(?:\.\d+){1,3}")


def _paths(file):
    return [path for path in (file["filename"], file.get("previous_filename")) if path]


def _is_document(path):
    return (path.startswith("docs/") or path == "README.md") and path.rsplit("/", 1)[-1].lower() not in PROTECTED_NAMES


def _is_lock_file(path):
    return path.rsplit("/", 1)[-1] == "packages.lock.json"


def _numbers(version):
    return tuple(int(part) for part in version.split("."))


def _version_problem(file):
    """Why the patch of a version file is more than patch and minor updates, or None."""
    name, line_form = file["filename"], VERSION_FILES[file["filename"]]
    lines = (file.get("patch") or "").splitlines()
    removed, added = ([line[1:] for line in lines if line.startswith(sign)] for sign in "-+")
    if not removed or len(removed) != len(added):
        return f"{name} changes more than versions"
    for old_line, new_line in zip(removed, added):
        old, new = line_form.match(old_line), line_form.match(new_line)
        if not old or not new or old["name"] != new["name"]:
            return f"{name} changes more than versions"
        if not VERSION.fullmatch(old["version"]) or not VERSION.fullmatch(new["version"]):
            return f"{name}: {old['version']} to {new['version']} is not a plain version update"
        before, after = _numbers(old["version"]), _numbers(new["version"])
        if before[0] != after[0]:
            return f"{name}: {old['version']} to {new['version']} is a major update"
        if after <= before:
            return f"{name}: {old['version']} to {new['version']} is not an update"
    return None


def review_tier(files):
    """("light" or "full", why) for the files of a pull request as GitHub's API lists them."""
    if not files:
        return "full", "no changed file listed"
    if all(_is_document(path) for file in files for path in _paths(file)):
        return "light", "only docs/ and README.md change"
    versions = [file for file in files if file["filename"] in VERSION_FILES]
    others = [file for file in files if file not in versions and not _is_lock_file(file["filename"])]
    if versions and not others and all(file["status"] == "modified" for file in files):
        problem = next(filter(None, map(_version_problem, versions)), None)
        return ("full", problem) if problem else ("light", "patch or minor dependency update")
    first = next(path for file in files for path in _paths(file) if not _is_document(path))
    return "full", f"{first} changes"
