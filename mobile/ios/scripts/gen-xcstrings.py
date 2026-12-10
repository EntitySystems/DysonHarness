#!/usr/bin/env python3
"""Regenerate DysonKit/Resources/Localizable.xcstrings from mobile/strings/v1/strings.json.

The shared strings are the source of truth (same keys as Android). `{N}` becomes `%N$@` (callers pass Strings),
a literal `%` becomes `%%`. Run after editing strings.json: `python3 mobile/ios/scripts/gen-xcstrings.py`.
"""
import json
import pathlib
import re

ios = pathlib.Path(__file__).resolve().parent.parent
shared = json.loads((ios.parent / "strings" / "v1" / "strings.json").read_text(encoding="utf-8"))
strings = {}
for key in sorted(shared):
    value = re.sub(r"\{(\d)\}", r"%\1$@", shared[key].replace("%", "%%"))
    strings[key] = {
        "extractionState": "manual",
        "localizations": {"en": {"stringUnit": {"state": "translated", "value": value}}},
    }
out = ios / "DysonKit" / "Resources" / "Localizable.xcstrings"
out.parent.mkdir(parents=True, exist_ok=True)
out.write_text(
    json.dumps({"sourceLanguage": "en", "strings": strings, "version": "1.0"}, ensure_ascii=False, indent=2) + "\n",
    encoding="utf-8",
    newline="\n",
)
print(f"{len(strings)} keys -> {out}")
