#!/usr/bin/env python3
"""Read-only consistency checker for card databases (e.g. CardsData.cdb).

Usage:
    python tools/check_cards.py <path/to/CardsData.cdb>

Checks:
  1. Every card has a non-empty Id, unique across the whole file.
  2. EventType / RstIds coupling:
       - Branch or Options  => RstIds must be non-empty
       - RstIds non-empty   => card must be Branch or Options
       - every id in RstIds exists and its card has Result checked
  3. RstIds may only be separated by ASCII commas (no newlines / other separators).
  4. RstText: empty for Branch cards; non-empty for all other cards (incl. Options).
  5. Title / Des:
       - Result cards: Title must be empty; Des must be non-empty when the parent
         card is Options, empty when the parent card is Branch.
       - Non-Result cards: Title and Des must be non-empty.
  6. Every Result card is referenced by at least one RstIds.

The script never writes to the target file or anywhere else. Exit code:
0 = no violations, 1 = violations found, 2 = could not read/parse the file.
"""
from __future__ import annotations

import hashlib
import json
import os
import re
import sys
from collections import defaultdict
from datetime import datetime


EVENT_TYPE_COLUMN = "EventType"
REQUIRED_FLAGS = ("Branch", "Result", "Options")
ILLEGAL_SEP_RE = re.compile(r"[\r\n，;；、]")
SPLIT_RE = re.compile(r"[,，;；、\r\n]+")

RULE_TITLES = {
    1: "Id 非空且全局唯一",
    2: "EventType 与 RstIds 双向约束及引用有效性",
    3: "RstIds 只能用英文逗号分隔（禁止换行符等）",
    4: "RstText：仅 Branch 留空，其余（含 Options）非空",
    5: "Title 仅 Result 留空；Des：Options 的 Result 子卡非空，Branch 的 Result 子卡留空",
    6: "所有 Result 卡牌都被引用",
}


def sha256_of(data: bytes) -> str:
    return hashlib.sha256(data).hexdigest()


def parse_flag_names(sheets: list) -> list[str]:
    """Read the ordered flag names from the EventType typeStr (index = bit)."""
    type_str = None
    for sheet in sheets:
        for col in sheet.get("columns", []) or []:
            if col.get("name") == EVENT_TYPE_COLUMN:
                ts = col.get("typeStr")
                if ts:
                    type_str = ts
                break
        if type_str:
            break
    if not type_str:
        raise ValueError(f"column '{EVENT_TYPE_COLUMN}' (or its typeStr) not found in any sheet")
    if ":" not in type_str:
        raise ValueError(f"unexpected {EVENT_TYPE_COLUMN} typeStr: {type_str!r}")
    names = [n.strip() for n in type_str.split(":", 1)[1].split(",")]
    for name in REQUIRED_FLAGS:
        if name not in names:
            raise ValueError(f"flag '{name}' not present in {EVENT_TYPE_COLUMN} typeStr: {type_str!r}")
    return names


def flag_bits(flag_names: list[str], name: str) -> int:
    return 1 << flag_names.index(name)


def is_blank(value) -> bool:
    if value is None:
        return True
    if isinstance(value, str):
        return value.strip() == ""
    return False


def as_id(value) -> tuple[str, str | None]:
    """Return (id_text, problem)."""
    if value is None:
        return "", None
    if isinstance(value, str):
        return value.strip(), None
    if isinstance(value, bool):
        return str(value).lower(), f"Id 不是字符串: {value!r}"
    if isinstance(value, (int, float)):
        return str(value), f"Id 不是字符串: {value!r}"
    return "", f"Id 类型异常: {type(value).__name__}"


def parse_event_type(value) -> tuple[int, str | None]:
    if value is None:
        return 0, None
    if isinstance(value, bool):
        return 0, f"EventType 是布尔值 {value!r}"
    if isinstance(value, int):
        return value, None
    if isinstance(value, float) and value.is_integer():
        return int(value), None
    if isinstance(value, str):
        s = value.strip()
        if s == "":
            return 0, None
        try:
            return int(s), None
        except ValueError:
            return 0, f"EventType 不是整数: {value!r}"
    return 0, f"EventType 类型异常: {type(value).__name__}"


def flag_summary(ev: int, flag_names: list[str]) -> str:
    selected = [name for i, name in enumerate(flag_names) if ev & (1 << i)]
    known_mask = (1 << len(flag_names)) - 1
    extra = ev & ~known_mask
    label = "+".join(selected) if selected else "无"
    if extra:
        label += f"+未知位({extra})"
    return f"EventType={ev} ({label})"


def disp_width(text: str) -> int:
    import unicodedata
    return sum(2 if unicodedata.east_asian_width(ch) in "WF" else 1 for ch in text)


def pad(text: str, width: int, right: bool = False) -> str:
    fill = " " * max(0, width - disp_width(text))
    return fill + text if right else text + fill


def preview(value, limit: int = 30) -> str:
    text = value if isinstance(value, str) else str(value)
    flat = re.sub(r"\s+", " ", text).strip()
    if len(flat) > limit:
        flat = flat[:limit] + "…"
    return f'"{flat}"（{len(text)} 字）'


def escaped(value: str, limit: int = 70) -> str:
    shown = value.replace("\r", "\\r").replace("\n", "\\n")
    if len(shown) > limit:
        shown = shown[:limit] + "…"
    return f'"{shown}"'


def main(argv: list[str]) -> int:
    if len(argv) < 2:
        print("usage: python tools/check_cards.py <path/to/CardsData.cdb>", file=sys.stderr)
        return 2
    path = argv[1]

    try:
        with open(path, "rb") as f:
            raw = f.read()
        st = os.stat(path)
    except OSError as ex:
        print(f"error: cannot read file: {ex}", file=sys.stderr)
        return 2

    try:
        digest = sha256_of(raw)
        data = json.loads(raw.decode("utf-8-sig"))
    except Exception as ex:
        print(f"error: cannot parse file: {ex}", file=sys.stderr)
        return 2

    sheets = data.get("sheets")
    if not isinstance(sheets, list):
        print("error: root JSON has no 'sheets' array", file=sys.stderr)
        return 2

    try:
        flag_names = parse_flag_names(sheets)
    except ValueError as ex:
        print(f"error: {ex}", file=sys.stderr)
        return 2

    BRANCH = flag_bits(flag_names, "Branch")
    RESULT = flag_bits(flag_names, "Result")
    OPTIONS = flag_bits(flag_names, "Options")

    # Each violation: dict(rule, kind, sheet, row, id, detail)
    violations: list[dict] = []
    hints: list[str] = []

    def add(rule: int, kind: str, card: dict, detail: str = "") -> None:
        violations.append({
            "rule": rule, "kind": kind, "sheet": card["sheet"],
            "row": card["row"], "id": card["id"] or "(无Id)", "detail": detail,
        })

    cards: list[dict] = []
    id_locations: dict[str, list[tuple[str, int]]] = defaultdict(list)
    sheet_order: list[str] = []

    # ---- Pass 1: collect cards, check Id presence / uniqueness ----
    for sheet in sheets:
        sheet_name = sheet.get("name", "(未命名)")
        sheet_order.append(sheet_name)
        for idx, line in enumerate(sheet.get("lines", []) or [], start=1):
            if not isinstance(line, dict):
                violations.append({
                    "rule": 1, "kind": "r1_bad_row", "sheet": sheet_name, "row": idx,
                    "id": "(无Id)", "detail": "行数据不是对象",
                })
                continue
            cid, id_problem = as_id(line.get("Id"))
            if id_problem:
                violations.append({
                    "rule": 1, "kind": "r1_bad_id", "sheet": sheet_name, "row": idx,
                    "id": cid or "(无Id)", "detail": id_problem,
                })
            elif cid == "":
                violations.append({
                    "rule": 1, "kind": "r1_missing_id", "sheet": sheet_name, "row": idx,
                    "id": "(无Id)", "detail": "Id 为空",
                })
            else:
                id_locations[cid].append((sheet_name, idx))

            ev_bits, ev_problem = parse_event_type(line.get(EVENT_TYPE_COLUMN))
            cards.append({
                "sheet": sheet_name, "row": idx, "id": cid, "bits": ev_bits,
                "line": line, "ev_problem": ev_problem,
            })

    for cid, locs in id_locations.items():
        if len(locs) > 1:
            where = "、".join(f"{s} 第 {r} 行" for s, r in locs)
            violations.append({
                "rule": 1, "kind": "r1_duplicate_id", "sheet": locs[0][0], "row": locs[0][1],
                "id": cid, "detail": f"重复出现 {len(locs)} 次：{where}",
            })

    by_id: dict[str, list[dict]] = defaultdict(list)
    for card in cards:
        if card["id"]:
            by_id[card["id"]].append(card)

    # ---- Pass 2: rules 2-6 ----
    # Collect references (lenient split, so format errors don't cascade) and the
    # parent cards of every referenced id.
    referenced_ids: set[str] = set()
    parents: dict[str, list[dict]] = defaultdict(list)
    for card in cards:
        rst_raw = card["line"].get("RstIds")
        if isinstance(rst_raw, str):
            for tok in (t.strip() for t in SPLIT_RE.split(rst_raw) if t.strip() != ""):
                referenced_ids.add(tok)
                parents[tok].append(card)
        elif rst_raw is not None:
            s = str(rst_raw).strip()
            if s:
                referenced_ids.add(s)
                parents[s].append(card)

    for card in cards:
        line = card["line"]
        ev = card["bits"]
        cid = card["id"]
        is_branch = bool(ev & BRANCH)
        is_options = bool(ev & OPTIONS)
        is_result = bool(ev & RESULT)
        is_branch_or_options = is_branch or is_options
        fsum = flag_summary(ev, flag_names)

        if card["ev_problem"]:
            add(2, "r2_ev_parse", card, card["ev_problem"])

        # RstIds tokens: lenient split for reference checks; strict format check in rule 3.
        rst_raw = line.get("RstIds")
        if isinstance(rst_raw, str):
            tokens = [t.strip() for t in SPLIT_RE.split(rst_raw) if t.strip() != ""]
            if ILLEGAL_SEP_RE.search(rst_raw):
                bad = sorted(set(ILLEGAL_SEP_RE.findall(rst_raw)))
                names = []
                for ch in bad:
                    if ch in "\r\n":
                        if "换行符" not in names:
                            names.append("换行符")
                    else:
                        names.append(f"“{ch}”")
                add(3, "r3_sep", card,
                    f"含{'、'.join(names)}（共 {len(tokens)} 个 id）：{escaped(rst_raw)}")
        elif rst_raw is None:
            tokens = []
        else:
            tokens = [str(rst_raw).strip()] if str(rst_raw).strip() else []
            add(3, "r3_sep", card, f"RstIds 不是字符串而是 {type(rst_raw).__name__}")

        # Rule 2: EventType <-> RstIds coupling and reference validity.
        if is_branch_or_options and not tokens:
            kinds = "+".join(n for n, on in (("Branch", is_branch), ("Options", is_options)) if on)
            add(2, "r2_empty", card, f"{fsum}，勾了 {kinds}")
        if not is_branch_or_options and tokens:
            add(2, "r2_unexpected", card,
                f"{fsum}，RstIds={escaped(str(rst_raw))}")
        if is_branch_or_options and tokens:
            seen: set[str] = set()
            for tok in tokens:
                if tok in seen:
                    hints.append(f"{card['sheet']} 第 {card['row']} 行 ({cid}) · RstIds 里重复列出 id \"{tok}\"")
                    continue
                seen.add(tok)
                targets = by_id.get(tok)
                if not targets:
                    add(2, "r2_ref_missing", card, f'引用的 "{tok}" 不存在')
                    continue
                if not any(t["bits"] & RESULT for t in targets):
                    t = targets[0]
                    t_loc = f"{t['sheet']} 第 {t['row']} 行"
                    add(2, "r2_ref_not_result", card,
                        f'→ "{tok}"（{t_loc}，{flag_summary(t["bits"], flag_names)}，未勾 Result）')
                if tok == cid:
                    hints.append(f"{card['sheet']} 第 {card['row']} 行 ({cid}) · RstIds 引用了自己")

        # Rule 4: RstText — only Branch must be empty; everything else non-empty.
        rst_text = line.get("RstText")
        if is_branch:
            if not is_blank(rst_text):
                add(4, "r4_branch_text", card, f"RstText={preview(rst_text)}")
        else:
            if is_blank(rst_text):
                add(4, "r4_nonbranch_empty", card, fsum)

        # Rule 5: Title / Des.
        title = line.get("Title")
        if is_result:
            if not is_blank(title):
                add(5, "r5_result_title", card, f"Title={preview(title)}")
        else:
            if is_blank(title):
                add(5, "r5_nonresult_title_empty", card, fsum)

        des = line.get("Des")
        if is_result:
            ps = parents.get(cid, [])
            branch_parent = any(p["bits"] & BRANCH for p in ps)
            options_parent = any(p["bits"] & OPTIONS for p in ps)
            if branch_parent and options_parent:
                hints.append(f"{card['sheet']} 第 {card['row']} 行 ({cid}) · 同时被 Branch 卡和 Options 卡引用，Des 规则冲突，未判定")
            elif options_parent:
                if is_blank(des):
                    add(5, "r5_opt_result_des_empty", card, "父卡是 Options，但 Des 为空")
            elif branch_parent:
                if not is_blank(des):
                    add(5, "r5_branch_result_des_filled", card, f"Des={preview(des)}")
            else:
                if not is_blank(des):
                    add(5, "r5_result_des_filled", card, f"Des={preview(des)}")
        else:
            if is_blank(des):
                add(5, "r5_nonresult_des_empty", card, fsum)

    # Rule 6: every Result card must be referenced by at least one RstIds.
    for card in cards:
        if card["bits"] & RESULT and card["id"] not in referenced_ids:
            add(6, "r6_unreferenced", card, f"{flag_summary(card['bits'], flag_names)}，未被任何 RstIds 引用")

    # ---- Report ----
    LINE = "=" * 78
    THIN = "-" * 78
    total = len(violations)
    by_rule: dict[int, list[dict]] = {n: [] for n in range(1, 7)}
    for v in violations:
        by_rule[v["rule"]].append(v)

    branch_n = sum(1 for c in cards if c["bits"] & BRANCH)
    options_n = sum(1 for c in cards if c["bits"] & OPTIONS)
    result_n = sum(1 for c in cards if c["bits"] & RESULT)
    referenced_results = sum(1 for c in cards if c["bits"] & RESULT and c["id"] in referenced_ids)

    print(LINE)
    print("CardsData.cdb 只读检查报告")
    print(LINE)
    print(f"文件      : {os.path.abspath(path)}")
    print(f"大小      : {len(raw)} 字节    修改时间: {datetime.fromtimestamp(st.st_mtime).strftime('%Y-%m-%d %H:%M:%S')}")
    print(f"SHA-256   : {digest}")
    print(f"规模      : {len(sheets)} 个 table，{len(cards)} 张卡牌")
    print(f"类型分布  : Branch {branch_n} 张 · Options {options_n} 张 · Result {result_n} 张")
    print(f"Result 引用: {referenced_results}/{result_n} 张被 RstIds 引用")
    print(f"位值      : Branch={BRANCH}  Result={RESULT}  Options={OPTIONS}（由 EventType 列 typeStr 解析）")
    print()
    title_w = max(disp_width(t) for t in RULE_TITLES.values()) + 2
    print("检查结论：")
    print(f"  {pad('规则', 4)}  {pad('检查内容', title_w)}结果")
    for n in range(1, 7):
        cnt = len(by_rule[n])
        status = "通过" if cnt == 0 else f"{cnt} 条违规"
        print(f"  {pad(str(n), 4)}  {pad(RULE_TITLES[n], title_w)}{status}")
    print(f"  {pad('合计', 4)}  {pad('', title_w)}{total} 条")
    print()

    def render_rule(n: int) -> None:
        items = by_rule[n]
        print(THIN)
        print(f"规则 {n} · {RULE_TITLES[n]} —— {len(items)} 条")
        print(THIN)
        if not items:
            print("  [通过]")
            print()
            return
        # kind -> label, mode ('list' = grouped by sheet as id(row); 'line' = one line per item)
        spec = {
            1: [("r1_bad_row", "行数据不是对象", "line"),
                ("r1_bad_id", "Id 类型异常", "line"),
                ("r1_missing_id", "Id 为空", "list"),
                ("r1_duplicate_id", "Id 全局重复", "line")],
            2: [("r2_ev_parse", "EventType 无法解析", "line"),
                ("r2_empty", "Branch/Options 卡但 RstIds 为空", "list"),
                ("r2_ref_missing", "RstIds 引用了不存在的 Id", "line"),
                ("r2_ref_not_result", "RstIds 引用的目标未勾选 Result", "line"),
                ("r2_unexpected", "RstIds 非空但不是 Branch/Options 卡", "line")],
            3: [("r3_sep", "RstIds 含非法分隔符（只允许英文逗号）", "line")],
            4: [("r4_branch_text", "Branch 卡但 RstText 不为空", "line"),
                ("r4_nonbranch_empty", "非 Branch 卡（含 Options）但 RstText 为空", "list")],
            5: [("r5_result_title", "Result 卡但 Title 不为空", "line"),
                ("r5_opt_result_des_empty", "Options 卡的 Result 子卡但 Des 为空", "list"),
                ("r5_branch_result_des_filled", "Branch 卡的 Result 子卡但 Des 不为空", "line"),
                ("r5_result_des_filled", "其他 Result 卡（无 Branch/Options 父卡）但 Des 不为空", "line"),
                ("r5_nonresult_title_empty", "非 Result 卡但 Title 为空", "list"),
                ("r5_nonresult_des_empty", "非 Result 卡但 Des 为空", "list")],
            6: [("r6_unreferenced", "Result 卡未被任何 RstIds 引用", "list")],
        }[n]

        letter = 0
        for kind, label, mode in spec:
            group = [v for v in items if v["kind"] == kind]
            if not group:
                continue
            letter += 1
            print(f"  {chr(64 + letter)}. {label}（{len(group)}）")
            if mode == "list":
                by_sheet: dict[str, list[dict]] = defaultdict(list)
                for v in group:
                    by_sheet[v["sheet"]].append(v)
                for sn in sheet_order:
                    entries = by_sheet.get(sn)
                    if not entries:
                        continue
                    pairs = ", ".join(f"{e['id']}({e['row']})" for e in entries)
                    print(f"     {sn:<16} {pairs}")
            else:
                for v in group:
                    detail = f"  {v['detail']}" if v["detail"] else ""
                    print(f"     {v['sheet']:<16} 第 {v['row']:>3} 行  {v['id']:<20}{detail}")
            print()

    for n in range(1, 7):
        render_rule(n)

    if hints:
        print(THIN)
        print(f"提示（不计入违规）—— {len(hints)} 条")
        print(THIN)
        for i, msg in enumerate(hints, start=1):
            print(f"  {i:>3}. {msg}")
        print()

    try:
        with open(path, "rb") as f:
            after = f.read()
        same = sha256_of(after) == digest
        print(f"检查前后文件一致: {'是（未做任何修改）' if same else '否（文件在检查期间被其他程序修改）'}")
    except OSError as ex:
        print(f"检查前后文件一致: 无法复核 ({ex})")

    return 0 if total == 0 else 1


if __name__ == "__main__":
    sys.exit(main(sys.argv))
