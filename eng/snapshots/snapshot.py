#!/usr/bin/env python3
"""Writes a design snapshot under docs/design from a read of its live planning document (RR-141).

The live documents are the source of truth; docs/design holds revision-stamped copies (CLAUDE.md, "Live planning
documents"). This script is the converter that produces those copies, so that every refresh is reproducible and
reviewable. Python standard library only.

Input: the JSON of one Claude Docs read of the document at the released revision ({"data": {"rev", "xml", "complete"}},
or a JSON array whose text element holds that object, as the read tool saves it). A single read must be complete,
with no gap left.

A long document comes back in pages (RR-148): the first read has complete=false and one or more gaps, each
<gap blocks='N' from='<id>'/>, and names in "next" the payload of the follow-up read. Repeat the read with that
payload, and again with each page's own "next", until a page's "next" is gone; save every page. Then give the first
read as <read.json> and each follow-up page with --page, in any order. Every page must be of the same document and at
the revision of the first read; each gap is filled from the page that starts at its "from" id, and must get exactly
the number of blocks or table rows it names. A gap left, a count that does not match, or a page not used is refused.

Usage:
  eng/snapshots/snapshot.py <read.json> <docs/design/snapshot.md> --revision <n> --date <YYYY-MM-DD>
  eng/snapshots/snapshot.py <read.json> <docs/design/snapshot.md> --revision <n> --date <YYYY-MM-DD>
      --page <page2.json> [--page <page3.json> ...]

The snapshot keeps its first seven lines (the header the repository owns: the SNAPSHOT marker, the revision line with
the live document's URL, and the notes under it). The revision line is rewritten to name the revision and date; the
body is the converted document, whose title must equal the snapshot's. Proved by eng/snapshots/test_snapshot.py, which CI runs.
"""

import argparse
import json
import re
import sys
import xml.etree.ElementTree as ET

HEADER_LINES = 7
REVISION_LINE = re.compile(r"(\(https://claude\.ai/[^)]*\)), revision \d+, taken [0-9-]+\.")


def _escape(text, code):
    # Prose: escape "<" so a Markdown renderer does not take <sha> for an HTML tag; code spans stay literal.
    return text if code else text.replace("<", "\\<")


MARKS = {"bold": "**", "italic": "*", "code": "`"}
INLINE_TAGS = {"text", "bold", "italic", "code", "link", "mention", "date", "dropdown", "embed", "hardBreak"}
BLOCK_TAGS = {"paragraph", "list", "table", "codeBlock", "blockquote", "embed", "horizontalRule"}


def _mark_run(child):
    """The mark of a run that is one bold, italic or code element, bare or wrapped in a text run with no other text."""
    if child.tag in MARKS:
        return child.tag, child
    if (child.tag == "text" and len(child) == 1 and child[0].tag in MARKS
            and not (child.text or "") and not (child[0].tail or "")):
        return child[0].tag, child[0]
    return None, None


def _wrap(tag, inner):
    """Wraps a run's text in its mark. A code span's fence is longer than any backtick run inside it (CommonMark)."""
    if tag != "code":
        return MARKS[tag] + inner + MARKS[tag]
    fence = "`" * (max((len(run) for run in re.findall(r"`+", inner)), default=0) + 1)
    pad = " " if inner.startswith("`") or inner.endswith("`") else ""
    return fence + pad + inner + pad + fence


def _inline(el, code=False):
    out = _escape(el.text or "", code)
    run = None  # [tag, text] of the open mark run; adjacent runs of one mark join into one span

    def flush():
        nonlocal out, run
        if run:
            out += _wrap(run[0], run[1])
            run = None

    for child in el:
        tag = child.tag
        if tag not in INLINE_TAGS:
            raise ValueError(f"unknown inline element <{tag}> in the read")
        mark_tag, mark_el = (None, None) if code else _mark_run(child)
        if mark_tag:
            inner = _inline(mark_el, mark_tag == "code")
            if inner:  # an empty run writes nothing
                if run and run[0] == mark_tag:
                    run[1] += inner
                else:
                    flush()
                    run = [mark_tag, inner]
            if child.tail:
                flush()
                out += _escape(child.tail, code)
            continue
        flush()
        if tag == "text" or (tag in MARKS and code):
            out += _inline(child, code or tag == "code")
        elif tag == "link":
            out += "[" + _inline(child, code) + "](" + child.get("href", "") + ")"
        elif tag == "mention":
            # RR-148: a person's mention carries a label or a name, another document's mention a title. A raw ref
            # (project/<uuid>) is never written into a snapshot.
            text = child.get("label") or child.get("name") or child.get("title")
            if not text:
                raise ValueError(f"a mention (ref {child.get('ref')!r}) has no label, name or title in the read")
            out += text.lstrip("@")
        elif tag == "date":
            out += child.get("value", "")
        elif tag == "dropdown":
            # The read carries the selected option's name; a status is never guessed from its index. A chip nobody
            # has picked yet has no index and is written as a visible empty choice.
            label = "".join(child.itertext()).strip()
            if child.get("index") is None and not label:
                out += "[ ]"
            elif not label:
                raise ValueError(f"a dropdown (enum {child.get('enum')}, index {child.get('index')}) has no label in the read")
            else:
                out += "[" + label + "]"
        elif tag == "embed":
            out += "<embed " + " ".join(f"{k}={v}" for k, v in child.attrib.items() if k not in ("id", "h", "rev")) + ">"
        elif tag == "hardBreak":
            out += "\n"
        out += _escape(child.tail or "", code)
    flush()
    return out


def _block(el, out, depth=0):
    tag = el.tag
    if tag not in BLOCK_TAGS:
        # An element the converter does not know (a pending section, for example) is refused, never dropped.
        raise ValueError(f"unknown block element <{tag}> in the read")
    if tag == "paragraph":
        text = _inline(el).strip()
        heading = el.get("heading")
        out.append("#" * int(heading) + " " + text if heading else text)
        out.append("")
    elif tag == "list":
        # depth is the indent, in columns, of this list's markers. Content under an item is indented by the width of
        # the item's marker (two columns for "- ", three for "1. "), as CommonMark needs for it to stay in the item.
        # The marker goes on the item's first line, whatever its first child is.
        kind = el.get("kind", "bullet")
        for i, item in enumerate(el):
            marker = f"{i + 1}. " if kind in ("ordered", "number") else "- "
            box = ("[x] " if item.get("checked") == "true" else "[ ] ") if kind == "check" else ""
            inner = depth + len(marker)
            first = True
            for child in item:
                if child.tag == "paragraph":
                    out.append(" " * depth + (marker + box if first else " " * len(marker)) + _inline(child).strip())
                elif child.tag == "list":
                    _block(child, out, inner)
                else:
                    lines = []
                    _block(child, lines, 0)
                    for n, line in enumerate(lines):
                        lead = " " * depth + marker + box if first and n == 0 else " " * inner
                        out.append(lead + line if line else line)
                first = False
        if depth == 0:
            out.append("")
    elif tag == "table":
        # A cell is one line: its hard breaks become <br>, and "|" is escaped. A cell holds paragraphs only.
        rows = []
        for row in el.iter("row"):
            cells = []
            for cell in row:
                for part in cell:
                    if part.tag != "paragraph":
                        raise ValueError(f"a table cell holds <{part.tag}>, which a Markdown table cannot")
                cells.append(" ".join(_inline(p).strip() for p in cell.iter("paragraph")).replace("|", "\\|").replace("\n", "<br>"))
            rows.append(cells)
        if rows:
            out.append("| " + " | ".join(rows[0]) + " |")
            out.append("|" + "---|" * len(rows[0]))
            out.extend("| " + " | ".join(row) + " |" for row in rows[1:])
            out.append("")
    elif tag == "codeBlock":
        # The fence is one backtick longer than the longest backtick run in the content, so the content cannot close it.
        # The content is written line by line, so a list item or a quote prefixes every line.
        content = "".join(el.itertext())
        fence = "`" * max(3, max((len(run) for run in re.findall(r"`+", content)), default=0) + 1)
        out.append(fence + (el.get("language") or ""))
        out.extend(content.split("\n"))
        out.append(fence)
        out.append("")
    elif tag == "blockquote":
        for child in el:
            start = len(out)
            _block(child, out, depth)
            out[start:] = ["> " + line for line in out[start:]]
    elif tag == "embed":
        out.append(f"*[Diagram in the live document: {el.get('caption', '')}]*")
        out.append("")
    elif tag == "horizontalRule":
        out.append("---")
        out.append("")


def convert(xml):
    """Converts the XML of a document read to the Markdown body of its snapshot."""
    root = ET.fromstring(xml)
    # A gap anywhere (a list item, table rows, a paragraph) means the read is not whole.
    gap = root.find(".//gap")
    if gap is not None:
        raise ValueError(f"the read has a gap of {gap.get('blocks')} blocks; give the follow-up page reads with --page")
    out = []
    for child in root:
        _block(child, out)
    return "\n".join(line.rstrip() for line in "\n".join(out).split("\n"))


def _load_data(path):
    """Returns the data object of a saved read: a JSON object, or a JSON array whose text element holds one."""
    with open(path, encoding="utf-8") as f:
        raw = json.load(f)
    if isinstance(raw, list):
        raw = next(json.loads(x["text"]) for x in raw if x.get("text", "").lstrip().startswith("{"))
    return raw["data"]


def load_read(path):
    """Returns the data object of a saved read, which must be complete."""
    data = _load_data(path)
    if not data.get("complete"):
        raise ValueError("the read is not complete; give the follow-up page reads with --page to merge them")
    return data


def _resolve_ids(root):
    """Writes every id in full. A read prints a session's first id in full and later ones short (".90"), taking the
    prefix of the last full id printed above it, in document order."""
    prefix = None
    for el in root.iter():
        ident = el.get("id")
        if not ident:
            continue
        if ident.startswith("."):
            if prefix is None:
                raise ValueError(f"the short id {ident!r} has no full id above it in the read")
            el.set("id", prefix + ident)
        else:
            prefix = ident[:ident.rindex(".")] if "." in ident else None


def _fill_count(blocks):
    """The blocks or rows a fill covers: its elements, plus those a gap inside it names for a later page."""
    return sum(int(b.get("blocks")) if b.tag == "gap" else 1 for b in blocks)


def merge_pages(first, pages):
    """Merges the follow-up page reads of a paged read into the first read and returns the whole document's XML (RR-148).

    first and pages are read data objects ({"rev", "xml", ...}). A gap <gap blocks='N' from='X'/> in the first read
    (or in a page merged into it) is filled by the page whose blocks start at X under the same parent: the page's
    <doc> names that parent in its "parent" attribute (none for the document itself), opens with a gap counting the
    blocks before X, which were read already, and then holds the blocks from X on. Refused: a page of another
    document or revision, a page that fills no gap, a fill whose count is not the gap's, and a gap left unfilled.
    """
    root = ET.fromstring(first["xml"])
    _resolve_ids(root)
    node, revision = root.get("node"), first.get("rev")
    fills = {}
    for number, page in enumerate(pages, start=2):
        if page.get("rev") != revision:
            raise ValueError(f"page {number} is of revision {page.get('rev')}, not {revision} as the first read")
        page_root = ET.fromstring(page["xml"])
        _resolve_ids(page_root)
        if page_root.get("rev") not in (None, str(revision)):
            raise ValueError(f"page {number} is of revision {page_root.get('rev')}, not {revision} as the first read")
        if page_root.get("node") != node:
            raise ValueError(f"page {number} is of document node {page_root.get('node')!r}, not {node!r}")
        parent = page_root.get("parent")
        container = page_root
        if parent is not None:
            matches = [c for c in page_root if c.get("id") == parent]
            if len(matches) != 1:
                raise ValueError(f"page {number} names parent {parent!r} but does not hold it")
            container = matches[0]
        children = list(container)
        before = 0
        if children and children[0].tag == "gap" and children[0].get("from") is None:
            before = int(children[0].get("blocks"))
            children = children[1:]
        if not children or children[0].tag == "gap":
            raise ValueError(f"page {number} holds no blocks to fill a gap with")
        key = (parent, children[0].get("id"))
        if key in fills:
            raise ValueError(f"pages {fills[key][0]} and {number} both start at {key[1]!r}")
        fills[key] = (number, before, children)

    used = set()
    while True:
        # The first gap left in document order, with the element that holds it.
        found = next(((holder, gap) for holder in root.iter() for gap in holder if gap.tag == "gap"), None)
        if found is None:
            break
        holder, gap = found
        parent = None if holder is root else holder.get("id")
        key = (parent, gap.get("from"))
        if key not in fills:
            raise ValueError(
                f"a gap of {gap.get('blocks')} blocks from {gap.get('from')!r} under {parent or 'the document'} "
                "is left; no page fills it")
        number, before, blocks = fills[key]
        siblings = list(holder)
        position = siblings.index(gap)
        if before != position:
            raise ValueError(f"page {number} starts after {before} blocks, but its gap follows {position}")
        if _fill_count(blocks) != int(gap.get("blocks")):
            raise ValueError(
                f"page {number} fills the gap from {gap.get('from')!r} with {_fill_count(blocks)} blocks, "
                f"but the gap names {gap.get('blocks')}")
        holder.remove(gap)
        for offset, block in enumerate(blocks):
            holder.insert(position + offset, block)
        used.add(number)
    unused = sorted(number for number, _, _ in fills.values() if number not in used)
    if unused:
        raise ValueError(f"page {', '.join(map(str, unused))} fills no gap of the read")
    root.attrib.pop("complete", None)
    return ET.tostring(root, encoding="unicode")


def write_snapshot(snapshot_text, body, revision, date):
    """Keeps the snapshot's header and its URL, names revision and date in its revision line, and replaces the body.

    The body must be the same document: its title line must equal the snapshot's, so a read written into the wrong
    snapshot is refused.
    """
    lines = snapshot_text.split("\n")
    header = lines[:HEADER_LINES]
    if len(lines) <= HEADER_LINES or not lines[HEADER_LINES].startswith("# "):
        raise ValueError(f"line {HEADER_LINES + 1} of the snapshot is not the document title")
    title = body.split("\n", 1)[0]
    if title != lines[HEADER_LINES]:
        raise ValueError(f"the read's title {title!r} is not the snapshot's {lines[HEADER_LINES]!r}")
    new_line, count = REVISION_LINE.subn(lambda m: f"{m.group(1)}, revision {revision}, taken {date}.", header[2])
    if count != 1:
        raise ValueError("line 3 of the snapshot holds no revision line to rewrite")
    header[2] = new_line
    return "\n".join(header) + "\n" + body.rstrip("\n") + "\n"


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__.split("\n\n")[0])
    parser.add_argument("read")
    parser.add_argument("snapshot")
    parser.add_argument("--page", action="append", default=[],
                        help="a follow-up page read of a paged read (RR-148); repeat for every page")
    parser.add_argument("--revision", required=True, type=int)
    parser.add_argument("--date", required=True)
    args = parser.parse_args(argv)
    if args.page:
        data = _load_data(args.read)
        xml = merge_pages(data, [_load_data(page) for page in args.page])
    else:
        data = load_read(args.read)
        xml = data["xml"]
    if data.get("rev") != args.revision:
        raise ValueError(f"the read is of revision {data.get('rev')}, not {args.revision}")
    with open(args.snapshot, encoding="utf-8") as f:
        current = f.read()
    result = write_snapshot(current, convert(xml), args.revision, args.date)
    with open(args.snapshot, "w", encoding="utf-8", newline="\n") as f:
        f.write(result)
    return 0


if __name__ == "__main__":
    sys.exit(main())
