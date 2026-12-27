#!/usr/bin/env python3
"""Writes a design snapshot under docs/design from a read of its live planning document (RR-141).

The live documents are the source of truth; docs/design holds revision-stamped copies (CLAUDE.md, "Live planning
documents"). This script is the converter that produces those copies, so that every refresh is reproducible and
reviewable. Python standard library only.

Input: the JSON of one Claude Docs read of the document at the released revision ({"data": {"rev", "xml", "complete"}},
or a JSON array whose text element holds that object, as the read tool saves it). Every read must be of --revision,
in both its "rev" field and the rev attribute of its XML root.

Usage:
  eng/snapshots/snapshot.py <read.json> <docs/design/snapshot.md> --revision <n> --date <YYYY-MM-DD>
  eng/snapshots/snapshot.py <read.json> <docs/design/snapshot.md> --revision <n> --date <YYYY-MM-DD>
      --page <page2.json> [--page <page3.json> ...]

Without --page, the read must be complete, with no gap left.

Paged reads (RR-148). A long document comes back in pages. What follows is what the real reads show (Phase 0
Specification rev 283, kept trimmed under eng/snapshots/fixtures):
- The first read has complete=false, and the read's "next" names the payload of the follow-up read. Where the read
  stops, it leaves <gap blocks='N' cap='true' from='<id>'/> as the last child of the element it stopped in: one in a
  table (blocks='3', three rows), one at the end of the document (blocks='119', 119 top-level blocks).
- N counts the immediate children of the gap's parent that are missing (rows of a table, top-level blocks of the
  document), not their descendants.
- A follow-up page is read with the "next" payload, then with each page's own "next" until it is gone. A page says
  which gap it fills: its <doc> names the gap's parent element in "parent" (no "parent" for the document itself) and
  holds that element; under it, a leading <gap blocks='K'/> counts the K children read already, and the children from
  the gap's "from" id on follow it. A page may say complete=false while more pages follow, with no gap of its own.
- Ids are printed in full once and short (".90") after, taking the prefix of the last full id above them.
Give the first read as <read.json> and each follow-up page with --page, in the order the reads were made. The pages
fill the read's gaps in document order, one page each, with exactly N children after a leading gap of exactly the
count of children before the gap. A follow-up page can itself be cut (Phase 0 Specification rev 420, five pages): it
then leaves gaps as a first read does, and the pages after it fill them in document order, before any later gap. A gap
left among the children a page brings counts for the N children it stands for.
Refused, so that a refresh stops rather than guesses: a page of another document or
revision, a gap with a missing or unknown attribute, a count that does not match, a page out of order, a gap left, a
page not used, a gap that is not the last child of its parent, a page that repeats
an id already read, and what the real reads have not shown (two gaps under one parent).

Mentions (RR-148). A person's mention is written from its label, then its name, without a leading "@". A mention of
another document (ref project/<id>) is written with the document's name from eng/snapshots/documents.json, never from
the read's title: the read fills the title from the document's current name at read time (and may cut it short), so a
snapshot pinned to a revision would change whenever a document is renamed. The map holds the documents CLAUDE.md
lists under "Live planning documents" and "Reference only", with CLAUDE.md's names; a test keeps the two in step. A
project ref the map does not hold, or any other ref without a label or name, is refused with an error naming the ref.

Embeds (RR-149). A block embed is written as a diagram line with its caption. An embed inside a line has no Markdown
form, and its attributes carry the name the read gives at read time, so it is refused rather than written raw.

The snapshot keeps its first seven lines (the header the repository owns: the SNAPSHOT marker, the revision line with
the live document's URL, and the notes under it). The revision line is rewritten to name the revision and date; the
body is the converted document, whose title must equal the snapshot's. Proved by eng/snapshots/test_snapshot.py, which CI runs.
"""

import argparse
import datetime
import json
import re
import sys
import os
import xml.etree.ElementTree as ET

HEADER_LINES = 7
DOCUMENTS_PATH = os.path.join(os.path.dirname(os.path.abspath(__file__)), "documents.json")
with open(DOCUMENTS_PATH, encoding="utf-8") as _f:
    DOCUMENTS = json.load(_f)  # document id -> name, for mentions of another document (RR-148)

# The gap attributes the real paged reads use (RR-148); a gap with any other set is refused.
FILL_GAP = {"blocks", "cap", "from"}  # where a read stops: a later page fills it
LEAD_GAP = {"blocks"}  # at the start of a page: the children read already
REVISION_LINE = re.compile(r"(\(https://claude\.ai/[^)]*\)), revision \d+, taken \d{4}-\d{2}-\d{2}\.$")

# Prose escaping (RR-148; the owner's rule of 2026-11-06 allows no character beyond these four, line-start markers and the
# "<" of before). A character is escaped only in a paragraph whose prose holds a pair that could become emphasis, a code
# span or a link, or that starts as a link definition ("[a]: b"), so posting_rule_id, "Relay:*" and [Accept] keep their
# text. The prose alone is searched, not what the converter writes itself. The tests hold the inputs this is proved for; it
# is not CommonMark's full rule, and a needless escape renders the same.
PAIRS = {
    "*": re.compile(r"(?<!\*)\*+(?=[^\s*]).*?(?<=[^\s*])\*+", re.DOTALL),
    "_": re.compile(r"(?<!\w)_+(?=[^\s_]).*?(?<=[^\s_])_+(?!\w)", re.DOTALL),
    "`": re.compile(r"(?<!`)(`+)(?!`).*?(?<!`)\1(?!`)", re.DOTALL),
    "[": re.compile(r"\[.*\]\(|^\s*\[[^\[\]]+\]:", re.DOTALL),  # a link, or a paragraph that would define one and vanish
}

# Known limits, each pinned by a test, for text that renders differently from the live document:
# - a heading whose text ends in " #" loses that "#";
# - a list item whose text is two dashes, whose first block is a horizontal rule, or which opens two nested bullet lists
#   down to an empty item ("- - -"), becomes a rule;
# - a chip followed by "(" becomes a link, and a paragraph that is a chip followed by ":" and text disappears;
# - a backslash before punctuation disappears, "&copy;" becomes its character, and "~~a~~" is struck through on GitHub;
# - two quotes in a row, or two lists of one kind, join into one.

# A paragraph that starts with one of these would start a heading, a list, a quote, a fence or a rule instead.
LONE_MARKER = re.compile(r"(?:-|\d+\.)\s*$")
LINE_START = re.compile(r"(?:(?:#{1,6}|[-+*]|\d{1,9}[.)])(?=\s|$)|>|~~~|```+(?=[^`]*$)|([-*_])(?:\s*\1){2,}\s*$)")


def _escape(text, code, special=""):
    """Prose: escapes "<", so a Markdown renderer does not take <sha> for an HTML tag, and the characters in special.
    Code spans stay literal."""
    if code:
        return text
    return re.sub("[" + re.escape("<" + special) + "]", lambda m: "\\" + m.group(), text)


def _escape_line_start(text):
    """Escapes a paragraph's leading block marker (RR-148): "- a" becomes "\\- a", "2026. a" becomes "2026\\. a"."""
    marker = LINE_START.match(text)
    if not marker:
        return text
    at = len(re.match(r"\d*", text).group())
    return text[:at] + "\\" + text[at:]


def _prose(el):
    """The text of a paragraph's plain text runs; code and everything written from an attribute is one neutral letter."""
    out = el.text or ""
    for child in el:
        out += _prose(child) if child.tag in ("text", "bold", "italic", "link") else "x"
        out += child.tail or ""
    return out


def _special(el):
    """The characters to escape in a paragraph's prose: those that would pair up into markup (see PAIRS)."""
    prose = _prose(el)
    return "".join(char for char, pair in PAIRS.items() if pair.search(prose))


MARKS = {"bold": "**", "italic": "*", "code": "`"}
INLINE_TAGS = {"text", "bold", "italic", "code", "link", "mention", "date", "dropdown", "embed", "hardBreak"}
LIST_KINDS = {"bullet", "ordered", "number", "check"}
BLOCK_TAGS = {"paragraph", "list", "table", "codeBlock", "blockquote", "embed", "horizontalRule"}


def _mark_run(child):
    """The mark of a run that is one bold, italic or code element, bare or wrapped in a text run with no other text."""
    if child.tag in MARKS:
        return child.tag, child
    if (child.tag == "text" and len(child) == 1 and child[0].tag in MARKS
            and not (child.text or "") and not (child[0].tail or "")):
        return child[0].tag, child[0]
    return None, None


def _fence(content, minimum):
    """A code fence one backtick longer than the longest backtick run in the content, so the content cannot close it."""
    return "`" * max(minimum, max((len(run) for run in re.findall(r"`+", content)), default=0) + 1)


def _wrap(tag, inner):
    """Wraps a run's text in its mark."""
    if tag != "code":
        # Whitespace at an edge goes outside the mark: "**a **" is not emphasis in CommonMark (RR-148).
        text = inner.strip()
        if not text:
            return inner
        start = inner.index(text)
        return inner[:start] + MARKS[tag] + text + MARKS[tag] + inner[start + len(text):]
    if "\n" in inner:
        raise ValueError(f"the code span {inner!r} holds a line break, which a Markdown code span cannot; ask the planner")
    fence = _fence(inner, 1)
    # Padded where CommonMark would strip a space from each side, or read a backtick as part of the fence.
    pad = " " if inner.startswith("`") or inner.endswith("`") or (inner[0] == inner[-1] == " " and inner.strip()) else ""
    return fence + pad + inner + pad + fence


def _check(el, children=(), text=False):
    """Refuses an element that holds anything but the children named, and text of its own unless text is true: what the
    converter does not write is refused, never dropped (RR-148)."""
    for child in el:
        if child.tag not in children:
            raise ValueError(f"a <{el.tag}> holds <{child.tag}>, which the converter does not know there")
    if not text and "".join([el.text or ""] + [child.tail or "" for child in el]).strip():
        raise ValueError(f"a <{el.tag}> holds text of its own, which the converter does not know there")


def _mention(el, code, special):
    """A mention's text (RR-148): a document from the fixed map, never from the read's title; a person from label or name."""
    ref = el.get("ref")
    if ref and ref.startswith("project/"):
        name = DOCUMENTS.get(ref[len("project/"):])
        if name is None:
            raise ValueError(f"the mention of {ref!r} names a document that is not in eng/snapshots/documents.json")
        return _escape(name, code, special)
    text = (el.get("label") or "").lstrip("@") or (el.get("name") or "").lstrip("@")
    if not text:
        # Stripped first, so a label or name of "@" alone is refused rather than written as nothing.
        raise ValueError(f"a mention ({'ref ' + repr(ref) if ref else 'no ref'}) has no label or name in the read")
    return _escape(text, code, special)


def _inline(el, code=False, special=""):
    """The Markdown of an element's inline content; a hard break is a newline, which the caller writes as <br>."""
    out = _escape(el.text or "", code, special)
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
            inner = _inline(mark_el, mark_tag == "code", special)
            if inner:  # an empty run writes nothing
                if run and run[0] == mark_tag:
                    run[1] += inner
                else:
                    flush()
                    run = [mark_tag, inner]
            if child.tail:
                flush()
                out += _escape(child.tail, code, special)
            continue
        flush()
        if tag in ("mention", "date", "hardBreak"):
            _check(child)
        if tag == "text" or (tag in MARKS and code):
            out += _inline(child, code or tag == "code", special)
        elif tag == "link":
            out += "[" + _inline(child, code, special) + "](" + child.get("href", "") + ")"
        elif tag == "mention":
            out += _mention(child, code, special)
        elif tag == "date":
            if not child.get("value"):
                raise ValueError("a date in the read has no value")
            out += child.get("value")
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
            # An embed inside a line has no Markdown form, and its raw attributes carry the name the read gives at read
            # time; it is refused, never written raw, so a refresh stops instead (RR-149). A block embed is a diagram.
            raise ValueError(f"an inline embed ({', '.join(f'{k}={v}' for k, v in child.attrib.items() if k not in ('id', 'h', 'rev'))}) "
                             "has no Markdown form; ask the planner")
        elif tag == "hardBreak":
            out += "\n"
        out += _escape(child.tail or "", code, special)
    flush()
    return out


def _paragraph(el):
    """A paragraph's text on one line. A hard break is written as <br>, which holds in a heading, a list item, a quote
    and a table cell alike, so no line of the paragraph can start a block of its own (RR-148)."""
    return _inline(el, special=_special(el)).strip().replace("\n", "<br>")


def _list(el, out):
    """Each item is written from the blocks it holds, whatever their kind: the marker goes before the item's first line
    and every other line is indented by the marker's width (two columns for "- ", three for "1. "), as CommonMark needs
    for it to stay in the item. An empty item is its marker alone."""
    _check(el, ("listItem",))
    kind = el.get("kind", "bullet")
    if kind not in LIST_KINDS:
        raise ValueError(f"a list has the kind {kind!r}, which the converter does not know")
    for i, item in enumerate(el):
        _check(item, BLOCK_TAGS)
        marker = f"{i + 1}. " if kind in ("ordered", "number") else "- "
        box = ("[x] " if item.get("checked") == "true" else "[ ] ") if kind == "check" else ""
        lines = []
        previous = None
        for child in item:
            block = []
            _block(child, block)
            # A list or a code block can follow a paragraph directly; anything else needs a blank line before it. So does a
            # list whose first line is its marker alone: "-" would underline the paragraph as a heading.
            tight = previous == "paragraph" and child.tag in ("list", "codeBlock") and not LONE_MARKER.match(block[0])
            if lines and lines[-1] and not tight:
                lines.append("")
            lines.extend(block)
            if child.tag != "codeBlock":
                while lines and not lines[-1]:
                    lines.pop()
            previous = child.tag
        out.append(marker + box + (lines[0] if lines else ""))
        out.extend(" " * len(marker) + line if line else line for line in lines[1:])
    out.append("")


def _block(el, out):
    tag = el.tag
    if tag not in BLOCK_TAGS:
        # An element the converter does not know (a pending section, for example) is refused, never dropped.
        raise ValueError(f"unknown block element <{tag}> in the read")
    if tag == "paragraph":
        text = _paragraph(el)
        heading = el.get("heading")
        out.append("#" * int(heading) + " " + text if heading else _escape_line_start(text))
        out.append("")
    elif tag == "list":
        _list(el, out)
    elif tag == "table":
        # A cell is one line, "|" is escaped, and a cell holds paragraphs only.
        _check(el, ("row",))
        rows = []
        for row in el:
            _check(row, ("cell",))
            cells = []
            for cell in row:
                _check(cell, ("paragraph",))
                cells.append(" ".join(_paragraph(p) for p in cell).replace("|", "\\|"))
            rows.append(cells)
        if rows:
            out.append("| " + " | ".join(rows[0]) + " |")
            out.append("|" + "---|" * len(rows[0]))
            out.extend("| " + " | ".join(row) + " |" for row in rows[1:])
            out.append("")
    elif tag == "codeBlock":
        # The content is written line by line, so a list item or a quote prefixes every line.
        _check(el, ("text",), text=True)
        for run in el:
            _check(run, text=True)
        content = "".join(el.itertext())
        fence = _fence(content, 3)
        out.append(fence + (el.get("language") or ""))
        out.extend(content.split("\n"))
        out.append(fence)
        out.append("")
    elif tag == "blockquote":
        _check(el, BLOCK_TAGS)
        for child in el:
            start = len(out)
            _block(child, out)
            out[start:] = ["> " + line for line in out[start:]]
    elif tag == "embed":
        _check(el)
        out.append(f"*[Diagram in the live document: {el.get('caption', '')}]*")
        out.append("")
    elif tag == "horizontalRule":
        _check(el)
        out.append("---")
        out.append("")


def convert(xml):
    """Converts the XML of a document read to the Markdown body of its snapshot."""
    root = ET.fromstring(xml)
    # A gap anywhere (a list item, table rows, a paragraph) means the read is not whole.
    gap = root.find(".//gap")
    if gap is not None:
        raise ValueError(f"the read has a gap of {gap.get('blocks')} blocks; give the follow-up page reads with --page")
    _check(root, BLOCK_TAGS)
    out = []
    for child in root:
        _block(child, out)
    return "\n".join(line.rstrip() for line in "\n".join(out).split("\n"))


def _load_data(path):
    """Returns the data object of a saved read: a JSON object, or a JSON array whose text element holds one."""
    with open(path, encoding="utf-8") as f:
        raw = json.load(f)
    if isinstance(raw, list):
        raw = next((json.loads(x["text"]) for x in raw if x.get("text", "").lstrip().startswith("{")), None)
        if raw is None:
            raise ValueError(f"{path} holds no text element with a JSON object; save the read tool's whole answer")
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


def _gap_blocks(gap, attributes, where):
    """The count a gap names. Its attributes must be exactly those the real reads use for that kind of gap (RR-148)."""
    if set(gap.attrib) != attributes or (gap.get("cap") not in (None, "true")) or not gap.get("blocks").isdigit():
        raise ValueError(f"{where} has a gap with attributes {dict(gap.attrib)}; a real read gives {sorted(attributes)}")
    return int(gap.get("blocks"))


def _open_gaps(element, where):
    """The gaps a read or a page leaves under element, in document order, each with its parent. A real read leaves at
    most one under a parent, as its last child (RR-148)."""
    parents = {child: parent for parent in element.iter() for child in parent}
    opened = [(gap, parents[gap]) for gap in element.iter("gap")]
    for gap, _ in opened:
        _gap_blocks(gap, FILL_GAP, where)
    if len({id(parent) for _, parent in opened}) != len(opened):
        raise ValueError(f"{where} has two gaps under one parent, which no real read has shown; ask the planner")
    for gap, parent in opened:
        if list(parent)[-1] is not gap:
            raise ValueError(f"the gap from {gap.get('from')!r} is not the last child of its parent, as a real read leaves it")
    return opened


def check_revision(data, revision, where):
    """A read must be of the revision named, in its "rev" field and in its XML root's rev attribute (RR-148)."""
    xml_revision = ET.fromstring(data["xml"]).get("rev")
    if data.get("rev") != revision or xml_revision != str(revision):
        raise ValueError(f"{where} is of revision {data.get('rev')} (XML {xml_revision}), not {revision}")


def merge_pages(first, pages):
    """Merges the follow-up pages of a paged read into the first read; returns the whole document's XML (RR-148).

    first and pages are read data objects ({"rev", "xml", ...}), the pages in the order they were read. See the module
    docstring for the format, taken from real reads, and for what is refused.
    """
    root = ET.fromstring(first["xml"])
    _resolve_ids(root)
    node, revision = root.get("node"), first.get("rev")
    if not node:
        raise ValueError("the first read names no document node; a real read always does")
    opened = _open_gaps(root, "the first read")

    for number, page in enumerate(pages, start=2):
        where = f"page {number}"
        if page.get("rev") != revision or ET.fromstring(page["xml"]).get("rev") != str(revision):
            raise ValueError(f"{where} is of revision {page.get('rev')}, not {revision} as the first read")
        if number - 2 >= len(opened):
            raise ValueError(f"{where} fills no gap of the read")
        page_root = ET.fromstring(page["xml"])
        _resolve_ids(page_root)
        if not page_root.get("node") or page_root.get("node") != node:
            raise ValueError(f"{where} is of document node {page_root.get('node')!r}, not {node!r}")
        gap, holder = opened[number - 2]
        parent = None if holder is root else holder.get("id")
        if page_root.get("parent") != parent:
            raise ValueError(f"{where} fills under {page_root.get('parent') or 'the document'}, but the next gap is "
                             f"under {parent or 'the document'}; give the pages in the order they were read")
        container = page_root
        if parent is not None:
            matches = [c for c in page_root if c.get("id") == parent]
            if len(page_root) != 1 or len(matches) != 1:
                raise ValueError(f"{where} names parent {parent!r} but does not hold it alone")
            container = matches[0]
        children = list(container)
        if not children or children[0].tag != "gap":
            raise ValueError(f"{where} does not open with the gap that counts the children read already")
        before = _gap_blocks(children[0], LEAD_GAP, where)
        blocks = children[1:]
        # A page that is itself cut leaves gaps as a first read does; the pages after it fill them, in document order.
        container.remove(children[0])
        left_open = [(inner, holder if parent_of is container else parent_of)
                     for inner, parent_of in _open_gaps(container, where)]
        if not blocks or blocks[0].get("id") != gap.get("from"):
            raise ValueError(f"{where} does not start at {gap.get('from')!r}, where the next gap resumes; give the "
                             "pages in the order they were read")
        known = {el.get("id") for el in root.iter() if el.get("id")}
        repeated = sorted({el.get("id") for block in blocks for el in block.iter() if el.get("id") in known})
        if repeated:
            raise ValueError(f"{where} repeats ids the merged read already holds: {', '.join(repeated[:5])}")
        position = list(holder).index(gap)
        if before != position:
            raise ValueError(f"{where} counts {before} children before it, but its gap follows {position}")
        filled = sum(_gap_blocks(block, FILL_GAP, where) if block.tag == "gap" else 1 for block in blocks)
        if filled != _gap_blocks(gap, FILL_GAP, "the read"):
            raise ValueError(f"{where} fills the gap from {gap.get('from')!r} with {filled} children, "
                             f"but the gap names {gap.get('blocks')}")
        holder.remove(gap)
        for offset, block in enumerate(blocks):
            holder.insert(position + offset, block)
        opened[number - 1:number - 1] = left_open
    if len(pages) < len(opened):
        left, _ = opened[len(pages)]
        raise ValueError(f"a gap of {left.get('blocks')} from {left.get('from')!r} is left; no page fills it")
    root.attrib.pop("complete", None)
    return ET.tostring(root, encoding="unicode")


def write_snapshot(snapshot_text, body, revision, date):
    """Keeps the snapshot's header and its URL, names revision and date in its revision line, and replaces the body.

    The body must be the same document: its title line must equal the snapshot's, so a read written into the wrong
    snapshot is refused.
    """
    if datetime.date.fromisoformat(date).isoformat() != date:
        raise ValueError(f"the date {date!r} is not written as YYYY-MM-DD")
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
                        help="a follow-up page of a paged read, in the order read (RR-148); repeat for every page")
    parser.add_argument("--revision", required=True, type=int)
    parser.add_argument("--date", required=True)
    args = parser.parse_args(argv)
    if args.page:
        data = _load_data(args.read)
        pages = [_load_data(page) for page in args.page]
        for number, read in enumerate([data] + pages, start=1):
            check_revision(read, args.revision, "the first read" if number == 1 else f"page {number}")
        xml = merge_pages(data, pages)
    else:
        data = load_read(args.read)
        check_revision(data, args.revision, "the read")
        xml = data["xml"]
    with open(args.snapshot, encoding="utf-8") as f:
        current = f.read()
    result = write_snapshot(current, convert(xml), args.revision, args.date)
    with open(args.snapshot, "w", encoding="utf-8", newline="\n") as f:
        f.write(result)
    return 0


if __name__ == "__main__":
    sys.exit(main())
