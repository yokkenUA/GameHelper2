#!/usr/bin/env python3
"""Regenerate GameHelper/Data/metaArt.json -- the BaseItemType.Id-last-segment -> ItemVisualIdentity
art-id bridge that core pricing (Core.Prices) uses to price items poe.ninja keys by art id (essences,
soul cores, runes, many currencies).

Run after a game patch (data-only update, then rebuild so the JSON is embedded):

    python tools/gen_metaart.py --root <dir>

<dir> (or env GH_GAME_DATA_ROOT) must contain `dump_dat.py` and `game_dat/BaseItemTypes.tsv`. Both are
EXTERNAL, untracked prerequisites: they live outside this repository (in the development project root,
next to the checkout), and `game_dat/BaseItemTypes.tsv` must be a fresh dump from the current patch
(its rows are foreign-key targets by index; a stale copy silently bridges the wrong items).

The script dumps ItemVisualIdentity via dump_dat.py, joins BaseItemTypes.tsv on the ItemVisualIdentity
FK and writes the entries that (a) are priced-category items, (b) have a NON-shared icon (used by exactly
one base type) or fall under the leveled / renamed-duplicate rules below, and (c) whose metadata id
differs from the art id. Shared-icon tier families (Chaos/Regal/... base/Greater/Perfect reuse one icon)
are deliberately excluded: the game appends a tier digit so their id already equals art+digit, which
poe.ninja mirrors; bridging them would collapse the tiers onto one price.

Output defaults to GameHelper/Data/metaArt.json of the repository this script lives in (override with --out).
"""
import argparse
import csv
import json
import os
import re
import subprocess
import sys
import tempfile

HERE = os.path.dirname(os.path.abspath(__file__))
REPO = os.path.dirname(HERE)
DEFAULT_OUT = os.path.join(REPO, "GameHelper", "Data", "metaArt.json")

# Only bridge items in categories that are priced (keeps the map small and avoids mapping gear).
RELEVANT = ("currency", "essence", "soulcore", "/rune", "ritual", "breach", "delirium",
            "abyss", "fragment", "expedition", "idol", "verisium", "gem", "omen",
            "distill", "catalyst", "augment", "tablet", "precursor", "pinnacle")


def rows(path):
    with open(path, encoding="utf-8") as f:
        return list(csv.reader((l for l in f if not l.startswith("#")), delimiter="\t"))


def main():
    ap = argparse.ArgumentParser(description="Regenerate GameHelper/Data/metaArt.json")
    ap.add_argument("--root", default=os.environ.get("GH_GAME_DATA_ROOT"),
                    help="directory containing dump_dat.py and game_dat/ (or env GH_GAME_DATA_ROOT)")
    ap.add_argument("--out", default=DEFAULT_OUT, help="output file (default: %(default)s)")
    args = ap.parse_args()
    if not args.root:
        ap.error("--root (or env GH_GAME_DATA_ROOT) is required")
    root = os.path.abspath(args.root)
    dumper = os.path.join(root, "dump_dat.py")
    bit = os.path.join(root, "game_dat", "BaseItemTypes.tsv")
    for needed in (dumper, bit):
        if not os.path.isfile(needed):
            ap.error(f"not found: {needed}")

    ivi_tsv = os.path.join(tempfile.gettempdir(), "IVI_metaart.tsv")
    subprocess.run([sys.executable, dumper, "ItemVisualIdentity", "--out", ivi_tsv, "--limit", "0"],
                   cwd=root, check=True)

    iv = rows(ivi_tsv)
    ci = {n: i for i, n in enumerate(iv[0])}
    dds = ci["DDSFile"]
    art_by_row = {}
    for r in iv[1:]:
        if len(r) <= dds:
            continue
        try:
            art_by_row[int(r[0])] = (r[dds].split("/")[-1].rsplit(".", 1)[0]) if r[dds] else ""
        except ValueError:
            pass

    bt = rows(bit)
    cb = {n: i for i, n in enumerate(bt[0])}
    idc, ivc, nmc = cb["Id"], cb["ItemVisualIdentity"], cb["Name"]

    recs, art_uses = [], {}
    for r in bt[1:]:
        if max(idc, ivc, nmc) >= len(r):
            continue
        try:
            art = art_by_row.get(int(r[ivc]), "")
        except ValueError:
            art = ""
        if not art:
            continue
        last = r[idc].split("/")[-1]
        recs.append((r[idc], last, art, r[nmc]))
        art_uses[art] = art_uses.get(art, 0) + 1

    bridge = {}

    # (1) Non-shared divergent items: the art id is used by exactly one base type and differs from
    #     the metaId. Direct metaId -> art (e.g. CurrencyGreaterEssenceLife -> GreaterLifeEssence).
    for bid, last, art, _name in recs:
        if art_uses[art] == 1 and last != art and any(k in bid.lower() for k in RELEVANT):
            bridge[last] = art

    # (2) Leveled families: one icon shared across many tiers/levels that all share ONE stem (the
    #     metaId minus its trailing digits), e.g. SkillGemUncut1..20 -> art "UncutSkillGem". The
    #     level is the trailing number IN the metapath, and poe.ninja keys these as art+level
    #     ("UncutSkillGem18"). We emit stem -> art; the lookup re-appends the number at run time.
    #     Excluded: families whose icon is shared by MULTIPLE distinct stems (feathers etc. -- those
    #     are distinct items, not one leveled series) and tier families where stem == art (Chaos /
    #     Regal: the game id already equals art+digit and matches poe.ninja natively).
    stems_per_art, path_per_art, names_per_art = {}, {}, {}
    for bid, last, art, name in recs:
        if "quest" in last.lower():
            continue  # tutorial/untradeable variants pollute the stem set
        stem = re.sub(r"\d+$", "", last)
        stems_per_art.setdefault(art, set()).add(stem)
        path_per_art.setdefault(art, bid)
        names_per_art.setdefault(art, set()).add(name)
    for art, stems in stems_per_art.items():
        if art_uses[art] > 1 and len(stems) == 1:
            (stem,) = tuple(stems)
            if stem and stem != art and any(k in path_per_art[art].lower() for k in RELEVANT):
                bridge[stem] = art

    # (3) Legacy/renamed duplicates: one icon shared by several NON-quest base types that resolve to
    #     DIFFERENT stems but the SAME display name -- the same item under an old and a new metadata id
    #     (ExpeditionLogbook / Expedition2Logbook, both "Expedition Logbook"). Pass (1) skips these
    #     (art_uses > 1) and pass (2) skips them (>1 stem), so neither maps them. poe.ninja keys
    #     them by the one shared icon, so map each divergent base's full last-segment straight to it.
    #     The same-name guard keeps this from ever collapsing a real tier family (Chaos vs Greater
    #     Chaos share an icon but differ in name) onto the base price.
    for bid, last, art, _name in recs:
        if "quest" in last.lower() or last == art:
            continue
        if (art_uses[art] > 1 and len(stems_per_art.get(art, ())) > 1
                and len(names_per_art.get(art, ())) == 1
                and any(k in bid.lower() for k in RELEVANT)):
            bridge.setdefault(last, art)

    out = os.path.abspath(args.out)
    with open(out, "w", encoding="utf-8") as f:
        json.dump(dict(sorted(bridge.items())), f, indent=0, ensure_ascii=False)
    print(f"wrote {out} ({len(bridge)} entries)")


if __name__ == "__main__":
    main()
