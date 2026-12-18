#!/usr/bin/env python3
# -*- coding: utf-8 -*-

"""
LMP Namespace & Using Directive Hygiene Tool.
Audits and normalizes C# namespaces, redundant using directives, and .editorconfig
import/qualification style rules (IMPORTS, IDE0001, IDE0002, IDE0005, IDE0065).

Usage:
  python Tools/strip_namespaces.py [--check | --fix] [--skip-format]
"""

import re
import subprocess
import sys
from pathlib import Path
from typing import Dict, List, Optional, Set, Tuple

tools_dir = Path(__file__).resolve().parent
if str(tools_dir) not in sys.path:
    sys.path.insert(0, str(tools_dir))

from common import Color, get_project_root, print_banner

EXCLUDED_DIRS = {"bin", "obj", "Tools", "SharpJaad.AAC", ".git", ".vs", ".idea"}
EXCLUDED_PREFIXES = ("publish", "UI/Controls/Repeater/")
EXEMPT_FILENAMES = {"GlobalUsings.cs", "AssemblyInfo.cs"}
NAMESPACE_EXEMPT_PATHS = {"Core/Globals.cs"}

GLOBAL_USING_RE = re.compile(r"^\s*global\s+using\s+([A-Za-z0-9_.]+)\s*;\s*$")
FILE_SCOPED_NS_RE = re.compile(r"(?m)^namespace\s+([A-Za-z0-9_.]+)\s*;")
BLOCK_SCOPED_NS_RE = re.compile(r"(?m)^\s*namespace\s+([A-Za-z0-9_.]+)\s*(?:\{|$)")
PLAIN_USING_RE = re.compile(r"^\s*using\s+([A-Za-z0-9_.]+)\s*;\s*$")


def load_global_usings(path: Path) -> Set[str]:
    result: Set[str] = set()
    if not path.is_file():
        return result
    for line in path.read_text(encoding="utf-8-sig").splitlines():
        m = GLOBAL_USING_RE.match(line)
        if m:
            result.add(m.group(1))
    return result


def iter_cs_files(root: Path) -> List[Path]:
    files: List[Path] = []
    for p in sorted(root.glob("*.cs")):
        if p.name not in EXEMPT_FILENAMES:
            files.append(p)

    for folder in ("Core", "UI", "Tests"):
        base = root / folder
        if not base.is_dir():
            continue
        for p in sorted(base.rglob("*.cs")):
            rel = p.relative_to(root).as_posix()
            parts = set(p.relative_to(root).parts)
            if parts & EXCLUDED_DIRS:
                continue
            if any(rel.startswith(prefix) for prefix in EXCLUDED_PREFIXES):
                continue
            if p.name in EXEMPT_FILENAMES:
                continue
            files.append(p)
    return files


def expected_namespace(root: Path, file_path: Path) -> str:
    rel_dir = file_path.parent.relative_to(root).as_posix()
    if rel_dir == ".":
        return "LMP"
    return "LMP." + rel_dir.replace("/", ".")


def process_file(
    root: Path,
    file_path: Path,
    global_usings: Set[str],
    fix_mode: bool,
) -> Tuple[List[str], bool]:
    rel = file_path.relative_to(root).as_posix()
    raw = file_path.read_bytes()
    has_bom = raw.startswith(b"\xef\xbb\xbf")
    text = raw.decode("utf-8-sig")
    newline = "\r\n" if "\r\n" in text else "\n"

    issues: List[str] = []
    modified = False

    # 1. Check namespace alignment
    exp_ns = expected_namespace(root, file_path)
    m_fs = FILE_SCOPED_NS_RE.search(text)
    current_ns: Optional[str] = None

    if m_fs:
        current_ns = m_fs.group(1)
        if rel not in NAMESPACE_EXEMPT_PATHS and current_ns != exp_ns:
            issues.append(f"{rel}: namespace '{current_ns}' != expected '{exp_ns}'")
            if fix_mode:
                text = (
                    text[: m_fs.start(1)]
                    + exp_ns
                    + text[m_fs.end(1) :]
                )
                current_ns = exp_ns
                modified = True
    else:
        m_blk = BLOCK_SCOPED_NS_RE.search(text)
        if m_blk:
            current_ns = m_blk.group(1)
            issues.append(
                f"{rel}: block-scoped namespace '{current_ns}' (expected file-scoped '{exp_ns}')"
            )

    # 2. Strip redundant/duplicate plain using directives in the top header
    lines = text.splitlines(keepends=True)
    new_lines: List[str] = []
    seen_usings: Set[str] = set()
    in_header = True

    for line in lines:
        stripped = line.strip()
        if in_header and (
            stripped.startswith("namespace ")
            or stripped.startswith("[")
            or stripped.startswith("public ")
            or stripped.startswith("internal ")
            or stripped.startswith("file ")
            or stripped.startswith("sealed ")
            or stripped.startswith("abstract ")
            or stripped.startswith("static ")
            or stripped.startswith("partial ")
        ):
            in_header = False

        if in_header:
            m_use = PLAIN_USING_RE.match(stripped)
            if m_use:
                ns = m_use.group(1)
                reason: Optional[str] = None
                if current_ns and ns == current_ns:
                    reason = "same as file namespace"
                elif ns in global_usings:
                    reason = "covered by GlobalUsings.cs"
                elif ns in seen_usings:
                    reason = "duplicate using"

                if reason:
                    issues.append(f"{rel}: redundant 'using {ns};' ({reason})")
                    if fix_mode:
                        modified = True
                        continue
                else:
                    seen_usings.add(ns)

        new_lines.append(line)

    if fix_mode and modified:
        updated = "".join(new_lines)
        if not updated.endswith(("\n", "\r")) and text.endswith(("\n", "\r")):
            updated += newline
        encoded = updated.encode("utf-8")
        if has_bom:
            encoded = b"\xef\xbb\xbf" + encoded
        file_path.write_bytes(encoded)

    return issues, modified


def run_dotnet_format(root: Path, fix_mode: bool) -> int:
    cmd = [
        "dotnet",
        "format",
        "style",
        "LMP.sln",
        "--severity",
        "warn",
        "--no-restore",
        "--verbosity",
        "minimal",
    ]
    if not fix_mode:
        cmd.append("--verify-no-changes")

    mode_label = "Applying" if fix_mode else "Verifying"
    print(f"{Color.YELLOW}>>> {mode_label} .editorconfig style rules via dotnet format...{Color.RESET}")
    res = subprocess.run(cmd, cwd=str(root))
    return res.returncode


def main() -> int:
    args = sys.argv[1:]
    if "-h" in args or "--help" in args:
        print(__doc__.strip())
        return 0

    fix_mode = "--fix" in args
    skip_format = "--skip-format" in args
    root = get_project_root()

    print_banner(
        "LMP Namespace & Using Hygiene",
        {
            "Root": root,
            "Mode": (Color.YELLOW + "Fix (--fix)" if fix_mode else Color.GRAY + "Check (--check)") + Color.RESET,
            "Roslyn Style": "Skipped (--skip-format)" if skip_format else "dotnet format style (--severity warn)",
        },
    )

    core_globals = load_global_usings(root / "Core" / "GlobalUsings.cs")
    ui_globals = load_global_usings(root / "UI" / "GlobalUsings.cs")

    files = iter_cs_files(root)
    all_issues: List[str] = []
    modified_files = 0

    for file_path in files:
        rel = file_path.relative_to(root).as_posix()
        globals_for_file = core_globals if rel.startswith("Core/") else ui_globals
        issues, modified = process_file(root, file_path, globals_for_file, fix_mode)
        all_issues.extend(issues)
        if modified:
            modified_files += 1

    print(f"Checked {len(files)} C# files (Stage 1: namespace & redundant using audit).")
    if all_issues:
        prefix = "Fixed" if fix_mode else "Found"
        color = Color.YELLOW if fix_mode else Color.RED
        print(f"{color}{prefix} {len(all_issues)} issue(s):{Color.RESET}")
        for item in all_issues:
            print(f"  - {item}")
    else:
        print(f"{Color.GREEN}✓ Stage 1 clean: 0 namespace/using issues.{Color.RESET}")

    format_rc = 0
    if not skip_format:
        print()
        format_rc = run_dotnet_format(root, fix_mode)
        if format_rc == 0:
            print(f"{Color.GREEN}✓ Stage 2 clean: dotnet format style passed.{Color.RESET}")
        else:
            print(f"{Color.RED}✗ Stage 2 failed with exit code {format_rc}.{Color.RESET}")

    print()
    if fix_mode:
        print(f"{Color.GREEN}Summary: modified {modified_files} file(s) in Stage 1; format exit code = {format_rc}.{Color.RESET}")
        return format_rc

    if all_issues or format_rc != 0:
        print(f"{Color.RED}Run 'python Tools/strip_namespaces.py --fix' to remediate.{Color.RESET}")
        return 1

    print(f"{Color.GREEN}✓ All namespace and .editorconfig style checks passed.{Color.RESET}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
