"""Verify restored NuGet packages against the workspace policy."""

import hashlib
import json
from pathlib import Path
import re
import sys
import xml.etree.ElementTree as ET


def policy_section(name, section):
    lines = (Path(".policy") / name).read_text(encoding="utf-8").splitlines()
    active = False
    entries = set()
    for line in map(str.strip, lines):
        if not line or line.startswith("#"):
            continue
        if line.startswith("["):
            active = line == f"[{section}]"
        elif active:
            entries.add(line.casefold())
    return entries


def check_package_names():
    denied = policy_section("packages-denied.txt", "nuget")
    report = json.load(sys.stdin)
    packages = {
        package["id"]
        for project in report["projects"]
        for framework in project.get("frameworks", [])
        for kind in ("topLevelPackages", "transitivePackages")
        for package in framework.get(kind, [])
    }
    failures = []
    for package in sorted(packages):
        name = package.casefold()
        if any(name.startswith(rule[:-1]) if rule.endswith("*") else name == rule for rule in denied):
            failures.append(f"Forbidden NuGet package: {package}")

    for tree in (Path("src"), Path("tests")):
        for project in tree.glob("*/*.csproj"):
            for element in ET.parse(project).iter():
                if element.tag.rsplit("}", 1)[-1] == "VersionOverride" or "VersionOverride" in element.attrib:
                    failures.append(f"VersionOverride is forbidden: {project}")
                    break
    return failures, len(packages)


class LicenceExpression:
    """Evaluate SPDX choices while parsing every branch and operator."""

    def __init__(self, expression, allowed):
        self.tokens = iter(re.findall(r"\(|\)|[^()\s]+", expression))
        self.current = next(self.tokens, None)
        self.allowed = allowed

    def consume(self):
        value = self.current
        self.current = next(self.tokens, None)
        return value

    def choice(self):
        allowed = self.requirements()
        while self.current == "OR":
            self.consume()
            alternative = self.requirements()
            allowed = allowed or alternative
        return allowed

    def requirements(self):
        allowed = self.term()
        while self.current == "AND":
            self.consume()
            requirement = self.term()
            allowed = allowed and requirement
        return allowed

    def term(self):
        token = self.consume()
        if token == "(":
            allowed = self.choice()
            if self.consume() != ")":
                raise ValueError("Unbalanced SPDX expression")
            return allowed
        if token is None or not re.fullmatch(r"[A-Za-z0-9.:-]+\+?", token) or token in {"AND", "OR", "WITH"}:
            raise ValueError("Expected SPDX identifier")
        if self.current == "WITH":
            self.consume()
            exception = self.consume()
            if exception is None or not re.fullmatch(r"[A-Za-z0-9.-]+", exception) or exception in {"AND", "OR", "WITH"}:
                raise ValueError("Expected SPDX exception identifier")
            return False
        return token.casefold() in self.allowed

    def accepted(self):
        allowed = self.choice()
        if self.current is not None:
            raise ValueError("Unexpected token in SPDX expression")
        return allowed


# This Aspire transitive package embeds the two-clause BSD text in its NuGet archive.
VERIFIED_FILES = {
    ("fractions/7.3.0", "license.txt", "2c02c9f02a8ba27ea7bcd5f75aad45bea7dccd0f55024c663d6e769800c0c841"): "BSD-2-Clause",
}


def restored_packages():
    for tree in (Path("src"), Path("tests")):
        for project in tree.glob("*/*.csproj"):
            assets = project.parent / "obj" / "project.assets.json"
            data = json.loads(assets.read_text(encoding="utf-8"))
            for package in data["libraries"].values():
                if package["type"] != "package":
                    continue
                relative = package["path"]
                name = relative.split("/", maxsplit=1)[0]
                for folder in data["packageFolders"]:
                    spec = Path(folder) / relative / f"{name}.nuspec"
                    if spec.is_file():
                        yield relative, spec
                        break
                else:
                    raise FileNotFoundError(f"Restored nuspec is missing: {relative}")


def check_licences():
    allowed = policy_section("licences-allowed.txt", "library")
    denied = {
        line.strip().casefold()
        for line in Path(".policy/licences-denied.txt").read_text(encoding="utf-8").splitlines()
        if line.strip() and not line.lstrip().startswith("#")
    }
    allowed -= denied
    failures = []
    packages = set(restored_packages())
    for package, spec in sorted(packages):
        licence = ET.parse(spec).find("./{*}metadata/{*}license")
        expression = None
        if licence is not None and licence.text:
            kind = licence.attrib.get("type")
            if kind == "expression":
                expression = licence.text
            elif kind == "file":
                embedded = (spec.parent / licence.text).resolve()
                if embedded.is_relative_to(spec.parent.resolve()) and embedded.is_file():
                    digest = hashlib.sha256(embedded.read_bytes()).hexdigest()
                    expression = VERIFIED_FILES.get((package, licence.text, digest))
        try:
            accepted = expression is not None and LicenceExpression(expression, allowed).accepted()
        except ValueError:
            accepted = False
        if not accepted:
            failures.append(f"Unapproved NuGet licence for {package}: {expression or 'unverified metadata'}")
    return failures, len(packages)


def main():
    action = {"packages": check_package_names, "licences": check_licences}[sys.argv[1]]
    failures, count = action()
    if failures:
        print("\n".join(failures), file=sys.stderr)
        return 1
    print(f"Checked {count} NuGet packages ({sys.argv[1]}).")
    return 0


if __name__ == "__main__":
    sys.exit(main())
