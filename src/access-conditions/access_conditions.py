#!/usr/bin/env python3
"""
From a person's two choices to the mods:accessCondition elements the platform writes.

The two choices are a Protected Access Level (PA1 ... PA-unassessed) and a Copyright Statement
(out-of-copyright, inc-low-risk, ...). Everything else is read from the access condition profile,
leeds.json, so this script follows the profile when it changes.

This is the same logic as the Preservation API's (StatementProfile.ResolveDerived and
DerivedAccessConditionWriter, issue #433), kept as short as possible, so that it can be read and
re-implemented elsewhere, for example in Goobi. It needs only Python 3.8 or later, and no packages.

    python access_conditions.py PA1 inc-low-risk     the elements for one div
    python access_conditions.py PA2 -                a level, but no statement
    python access_conditions.py --list               the values you can choose
    python access_conditions.py --table              every combination, to check a port against

By default it reads leeds.json from beside this script, or else from the Preservation API's
AccessConditionProfiles folder in this repository. Use --profile to read another.

Three things it leaves out:
- Inheritance. A div that sets neither choice inherits both from its nearest ancestor that does.
  A div that sets only one takes the other from its ancestors, and its tier comes from the two
  together. Pass this script the values in effect for the div, its own or inherited.
- IIIF. The statement's public text (requiredStatement) goes only into the IIIF Manifest, never
  into METS.
- Several levels on one div. The platform accepts more than one restriction level on a div, for
  third-party or legacy METS, and keeps the most restrictive tier they give (the one latest in the
  tier's list of values). This script takes one level, which is all Goobi writes; a port that
  reads other METS needs the rest of the rule.
"""
import argparse
import json
import sys
from pathlib import Path
from xml.sax.saxutils import escape, quoteattr

NONE = "__none__"  # a matrix key meaning "nothing chosen"
ANY = "*"          # a matrix key meaning "anything else"

RESTRICTION_TYPE = "restriction on access"  # the Protected Access Level
RIGHTS_TYPE = "use and reproduction"        # the statement's rights statement URI
NO_RIGHTS = "null"                          # written when a known statement has no rights URI


def lookup(matrix, row, column):
    """One matrix cell. At each level, a specific key beats "*"."""
    cells = matrix[row] if row in matrix else matrix.get(ANY)
    if cells is None:
        return None
    return cells[column] if column in cells else cells.get(ANY)


def access_conditions(profile, level, statement):
    """
    The (type, value) pairs the platform writes into a div's MODS, for a Protected Access Level
    and a Copyright Statement. Either can be None, for "not chosen".
    """
    # With neither chosen, nothing is written: no tier either, for now (issue #539).
    if level is None and statement is None:
        return []

    statements = profile["statements"]
    known = {s["value"]: s for s in statements["values"]}
    entries = {e["id"]: e for e in statements.get("iiif", {}).get("entries", [])}
    result = []

    # 1. The two choices themselves, as chosen.
    if level is not None:
        result.append((RESTRICTION_TYPE, level))
    if statement is not None:
        result.append((statements["type"], statement))

        # 2. The rights statement: the URI of the statement's IIIF entry. A statement the profile
        #    doesn't know leaves the div's rights as they were, so nothing is written for it.
        if statement in known:
            entry = entries.get(known[statement].get("iiif"), {})
            result.append((RIGHTS_TYPE, entry.get("rights") or NO_RIGHTS))

    # 3. Each derived value (for Leeds, the tier) from its matrix. The row is the level. The column
    #    is the statement's category (its copyright status). An unknown statement matches only "*".
    row = level if level is not None else NONE
    if statement is None:
        column = NONE
    else:
        column = known.get(statement, {}).get("category") or ANY
    for derived in statements.get("derived", []):
        value = lookup(derived["matrix"], row, column)
        if value is not None:
            result.append((derived["type"], value))

    return result


def as_mods(pairs):
    return "\n".join(
        f"<mods:accessCondition type={quoteattr(t)}>{escape(v)}</mods:accessCondition>" for t, v in pairs)


def default_profile_path():
    here = Path(__file__).resolve().parent
    beside = here / "leeds.json"
    if beside.exists():
        return beside
    return here.parent / "DigitalPreservation" / "Preservation.API" / "AccessConditionProfiles" / "leeds.json"


def main():
    parser = argparse.ArgumentParser(description="Choices to mods:accessCondition values, from the profile.")
    parser.add_argument("level", nargs="?", help="Protected Access Level, e.g. PA1; '-' for none")
    parser.add_argument("statement", nargs="?", help="Copyright Statement, e.g. inc-low-risk; '-' for none")
    parser.add_argument("--profile", type=Path, default=None, help="the profile (default: leeds.json)")
    parser.add_argument("--list", action="store_true", help="list the values you can choose")
    parser.add_argument("--table", action="store_true", help="print every combination, tab-separated")
    args = parser.parse_args()

    profile_path = args.profile or default_profile_path()
    with open(profile_path, encoding="utf-8") as f:
        profile = json.load(f)
    levels = [v["value"] for v in profile["restrictionAxis"]["values"]]
    statements = profile["statements"]["values"]

    if args.list:
        print(f"{profile['name']}, profile version {profile['version']}\n")
        print(profile["restrictionAxis"]["label"] + ":")
        for v in profile["restrictionAxis"]["values"]:
            print(f"  {v['value']:<16} {v['label']}")
        print("\n" + profile["statements"]["label"] + ":")
        for s in statements:
            print(f"  {s['value']:<28} [{s.get('category')}] {s['label']}")
        return

    if args.table:
        derived = [d["type"] for d in profile["statements"].get("derived", [])]
        print("\t".join(["level", "statement", RIGHTS_TYPE] + derived))
        for level in levels + [None]:
            for statement in [s["value"] for s in statements] + [None]:
                values = dict(access_conditions(profile, level, statement))
                print("\t".join([level or "-", statement or "-", values.get(RIGHTS_TYPE, "-")]
                                + [values.get(t, "-") for t in derived]))
        return

    if args.level is None:
        parser.error("give a level and a statement, or --list, or --table")
    level = None if args.level == "-" else args.level
    statement = None if args.statement in (None, "-") else args.statement
    if level is not None and level not in levels:
        print(f"warning: level {level!r} isn't in the profile; the matrix's '*' row applies", file=sys.stderr)
    if statement is not None and statement not in {s["value"] for s in statements}:
        print(f"warning: statement {statement!r} isn't in the profile; no rights statement is written, "
              "and only '*' cells match", file=sys.stderr)
    print(as_mods(access_conditions(profile, level, statement)))


if __name__ == "__main__":
    main()
