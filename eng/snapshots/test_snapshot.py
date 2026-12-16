"""Fixture tests for the snapshot converter (RR-141, RR-148). Run by CI: python3 -m unittest discover -s eng/snapshots."""

import json
import os
import sys
import tempfile
import unittest

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import snapshot  # noqa: E402

FIXTURE_XML = (
    "<doc node='n' rev='9'>"
    "<paragraph id='a' heading='1'><text id='b'>Themis Fixture</text></paragraph>"
    "<paragraph id='c'><mention id='d' label='@Sebastian Hansson'/><text id='e'> wrote </text>"
    "<bold id='f'>bold</bold><text id='g'>, </text><italic id='h'>italic</italic><text id='i'> and </text>"
    "<link id='j' href='https://example.com'>a link</link><text id='k'> on </text><date id='l' value='2026-11-05'/>"
    "<text id='m'>.</text></paragraph>"
    "<paragraph id='n'><text id='o'>A summary named \"Themis review of &lt;sha&gt;\" and </text>"
    "<text id='p'><code>Item</code></text><text id='q'><code>Company</code></text>"
    "<text id='r'><code>.item_posting_group</code></text><text id='s'>; a span keeps </text>"
    "<text id='t'><code>a &lt;b&gt;</code></text><text id='u'>.</text></paragraph>"
    "<list id='v' kind='check'><listItem id='w' checked='true'><paragraph id='x'><text id='y'>Done</text></paragraph>"
    "</listItem><listItem id='z'><paragraph id='aa'><text id='ab'>Open</text></paragraph></listItem></list>"
    "<list id='ac' kind='ordered'><listItem id='ad'><paragraph id='ae'><text id='af'>First</text></paragraph>"
    "<list id='ag' kind='bullet'><listItem id='ah'><paragraph id='ai'><text id='aj'>Nested</text></paragraph>"
    "</listItem></list></listItem></list>"
    "<table id='ak'><row id='al'><cell id='am'><paragraph id='an'><text id='ao'>ID</text></paragraph></cell>"
    "<cell id='ap'><paragraph id='aq'><text id='ar'>Status</text></paragraph></cell></row>"
    "<row id='as'><cell id='at'><paragraph id='au'><text id='av'>D-1 a|b</text></paragraph></cell>"
    "<cell id='aw'><paragraph id='ax'><dropdown id='ay' enum='43671c2e-fff4' index='0'>Decided</dropdown></paragraph></cell></row>"
    "</table>"
    "<codeBlock id='az' language='markdown'>Keep &lt;sha&gt; as it is</codeBlock>"
    "<paragraph id='ba'><bold id='bb'></bold><text id='bc'>Trailing space   </text></paragraph>"
    "</doc>"
)

FIXTURE_MARKDOWN = "\n".join([
    "# Themis Fixture",
    "",
    "Sebastian Hansson wrote **bold**, *italic* and [a link](https://example.com) on 2026-11-05.",
    "",
    "A summary named \"Themis review of \\<sha>\" and `ItemCompany.item_posting_group`; a span keeps `a <b>`.",
    "",
    "- [x] Done",
    "- [ ] Open",
    "",
    "1. First",
    "   - Nested",
    "",
    "| ID | Status |",
    "|---|---|",
    "| D-1 a\\|b | [Decided] |",
    "",
    "```markdown",
    "Keep <sha> as it is",
    "```",
    "",
    "Trailing space",
    "",
])

HEADER = "\n".join([
    "<!-- SNAPSHOT. Do not edit by hand. Regenerate from the live document. -->",
    "",
    "> **Snapshot** of the live document *Themis Fixture* (https://claude.ai/code/artifact/old), revision 1, taken 2026-01-01.",
    "> The live document is authoritative.",
    "> Where this copy and the live document differ, the live document wins.",
    "> Diagrams are not reproduced; their captions are kept in place.",
    "",
])


def _convert_paragraph(inner):
    return snapshot.convert(f"<doc node='n' rev='1'><paragraph id='p'>{inner}</paragraph></doc>").rstrip("\n")


class ConvertTests(unittest.TestCase):
    def test_RR_141_the_converter_writes_the_fixture_document_as_its_expected_markdown(self):
        self.assertEqual(FIXTURE_MARKDOWN, snapshot.convert(FIXTURE_XML))

    def test_RR_141_a_gap_anywhere_in_the_read_is_refused(self):
        gaps = [
            "<gap blocks='3'/>",
            "<list kind='bullet'><listItem><paragraph><text>a</text></paragraph></listItem><gap blocks='2'/></list>",
            "<table><row><cell><paragraph><text>a</text></paragraph></cell></row><gap blocks='3'/></table>",
            "<paragraph><text>a</text><gap blocks='1'/></paragraph>",
        ]
        for gap in gaps:
            with self.subTest(gap=gap), self.assertRaises(ValueError):
                snapshot.convert(f"<doc node='n' rev='9'>{gap}</doc>")

    def test_RR_141_empty_marks_write_nothing_and_literal_asterisks_are_kept(self):
        self.assertEqual("Foo", _convert_paragraph("<italic></italic><text>Foo</text>"))
        self.assertEqual("a b", _convert_paragraph("<text>a </text><code></code><text>b</text>"))
        self.assertEqual("****1234", _convert_paragraph("<text>****1234</text>"))
        self.assertEqual("`a****b`", _convert_paragraph("<code>a****b</code>"))
        block = snapshot.convert("<doc node='n' rev='1'><codeBlock>Password=****</codeBlock></doc>")
        self.assertIn("Password=****", block)

    def test_RR_141_adjacent_runs_of_one_mark_join_into_one_span(self):
        self.assertEqual("**a b** c", _convert_paragraph("<bold>a</bold><text><bold> b</bold></text><text> c</text>"))
        self.assertEqual("**a** **b**", _convert_paragraph("<bold>a</bold><text> </text><bold>b</bold>"))

    def test_RR_141_a_hard_break_in_a_table_cell_stays_on_the_row(self):
        table = snapshot.convert(
            "<doc node='n' rev='1'><table><row><cell><paragraph><text>H</text></paragraph></cell></row>"
            "<row><cell><paragraph><text>line1</text><hardBreak/><text>line2</text></paragraph></cell></row></table></doc>")
        self.assertIn("| line1<br>line2 |", table.split("\n"))

    def test_RR_141_a_code_block_holding_a_fence_gets_a_longer_fence(self):
        block = snapshot.convert("<doc node='n' rev='1'><codeBlock language='markdown'>a\n```\nb</codeBlock></doc>")
        self.assertEqual(["````markdown", "a", "```", "b", "````", ""], block.split("\n"))

    def test_RR_141_content_under_a_list_item_is_indented_by_the_marker_width(self):
        doc = snapshot.convert(
            "<doc node='n' rev='1'><list kind='ordered'><listItem><paragraph><text>One</text></paragraph>"
            "<codeBlock>x</codeBlock></listItem></list></doc>")
        self.assertEqual(["1. One", "   ```", "   x", "   ```", "", ""], doc.split("\n"))

    def test_RR_141_a_dropdown_without_its_label_in_the_read_is_refused(self):
        with self.assertRaises(ValueError):
            _convert_paragraph("<dropdown enum='43671c2e-fff4' index='7'/>")

    def test_RR_141_a_dropdown_nobody_has_picked_is_written_as_an_empty_choice(self):
        self.assertEqual("Decision: [ ]", _convert_paragraph("<text>Decision: </text><dropdown enum='67728217-b1e3'/>"))

    def test_RR_141_every_line_of_a_code_block_in_a_list_item_or_a_quote_is_prefixed(self):
        doc = snapshot.convert(
            "<doc node='n' rev='1'><list kind='ordered'><listItem><paragraph><text>Run</text></paragraph>"
            "<codeBlock language='bash'>docker compose up -d\ndotnet run</codeBlock></listItem>"
            "<listItem><paragraph><text>Next</text></paragraph></listItem></list></doc>")
        self.assertEqual(["1. Run", "   ```bash", "   docker compose up -d", "   dotnet run", "   ```", "", "2. Next", ""], doc.split("\n"))
        quote = snapshot.convert("<doc node='n' rev='1'><blockquote><codeBlock>a\nb</codeBlock></blockquote></doc>")
        self.assertEqual(["> ```", "> a", "> b", "> ```", ">"], quote.split("\n")[:5])

    def test_RR_141_an_item_that_starts_with_a_code_block_keeps_its_marker(self):
        doc = snapshot.convert(
            "<doc node='n' rev='1'><list kind='ordered'><listItem><paragraph><text>A</text></paragraph></listItem>"
            "<listItem><codeBlock>x</codeBlock></listItem><listItem><paragraph><text>C</text></paragraph></listItem></list></doc>")
        self.assertEqual(["1. A", "2. ```", "   x", "   ```", "", "3. C", ""], doc.split("\n"))

    def test_RR_141_an_inline_code_span_holding_a_backtick_gets_a_longer_fence(self):
        self.assertEqual("``a`b``", _convert_paragraph("<code>a`b</code>"))
        self.assertEqual("`` `x ``", _convert_paragraph("<code>`x</code>"))
        self.assertEqual("``a`b``", _convert_paragraph("<text><code>a`</code></text><text><code>b</code></text>"))

    def test_RR_141_content_the_converter_does_not_know_is_refused(self):
        unknown = [
            "<paragraph heading='2'><text>Risks</text></paragraph><pending id='x' intent='Risks'/>",
            "<paragraph><text>a</text><widget/></paragraph>",
            "<table><row><cell><codeBlock>x</codeBlock></cell></row></table>",
        ]
        for xml in unknown:
            with self.subTest(xml=xml), self.assertRaises(ValueError):
                snapshot.convert(f"<doc node='n' rev='1'>{xml}</doc>")


    def test_RR_148_a_mention_of_another_document_is_written_as_its_title(self):
        self.assertEqual(
            "See Themis Foundation Design.",
            _convert_paragraph("<text>See </text><mention ref='project/51f4caaa-2d53-4cc2-b486-0be0a7366534' "
                               "title='Themis Foundation Design'/><text>.</text>"))

    def test_RR_148_a_mention_takes_its_label_then_its_name_then_its_title(self):
        self.assertEqual("Label", _convert_paragraph("<mention label='@Label' name='Name' title='Title' ref='project/x'/>"))
        self.assertEqual("Name", _convert_paragraph("<mention name='Name' title='Title' ref='project/x'/>"))

    def test_RR_148_a_mention_without_label_name_or_title_is_refused_and_its_ref_never_written(self):
        with self.assertRaises(ValueError) as refused:
            _convert_paragraph("<mention ref='project/51f4caaa-2d53-4cc2-b486-0be0a7366534'/>")
        self.assertIn("no label, name or title", str(refused.exception))


class SnapshotTests(unittest.TestCase):
    def test_RR_141_the_header_and_its_url_are_kept_and_the_revision_line_names_the_new_revision_and_date(self):
        current = HEADER + "\n# Themis Fixture\n\nOld body\n"
        result = snapshot.write_snapshot(current, FIXTURE_MARKDOWN, 9, "2026-11-05")
        lines = result.split("\n")
        self.assertEqual(HEADER.split("\n")[:2], lines[:2])
        self.assertEqual("> **Snapshot** of the live document *Themis Fixture* (https://claude.ai/code/artifact/old), revision 9, taken 2026-11-05.", lines[2])
        self.assertEqual(HEADER.split("\n")[3:7], lines[3:7])
        self.assertEqual(FIXTURE_MARKDOWN.rstrip("\n") + "\n", "\n".join(lines[7:]))

    def test_RR_141_a_snapshot_without_its_header_is_refused(self):
        with self.assertRaises(ValueError):
            snapshot.write_snapshot("# Themis Fixture\n\nBody\n", FIXTURE_MARKDOWN, 9, "2026-11-05")

    def test_RR_141_a_read_of_another_document_is_refused(self):
        current = HEADER + "\n# Themis Other Document\n\nOld body\n"
        with self.assertRaises(ValueError):
            snapshot.write_snapshot(current, FIXTURE_MARKDOWN, 9, "2026-11-05")

    def test_RR_141_the_command_line_refuses_an_incomplete_read_and_a_read_of_another_revision(self):
        with tempfile.TemporaryDirectory() as directory:
            target = os.path.join(directory, "snapshot.md")
            with open(target, "w", encoding="utf-8") as f:
                f.write(HEADER + "\n# Themis Fixture\n\nOld body\n")
            incomplete = os.path.join(directory, "incomplete.json")
            with open(incomplete, "w", encoding="utf-8") as f:
                json.dump({"data": {"rev": 9, "complete": False, "xml": FIXTURE_XML}}, f)
            other = os.path.join(directory, "other.json")
            with open(other, "w", encoding="utf-8") as f:
                json.dump({"data": {"rev": 8, "complete": True, "xml": FIXTURE_XML}}, f)
            args = [target, "--revision", "9", "--date", "2026-11-05"]
            with self.assertRaises(ValueError):
                snapshot.main([incomplete] + args)
            with self.assertRaises(ValueError):
                snapshot.main([other] + args)

    def test_RR_141_the_command_line_writes_the_snapshot_from_a_read_saved_as_the_read_tool_saves_it(self):
        with tempfile.TemporaryDirectory() as directory:
            target = os.path.join(directory, "snapshot.md")
            with open(target, "w", encoding="utf-8") as f:
                f.write(HEADER + "\n# Themis Fixture\n\nOld body\n")
            saved = os.path.join(directory, "read.json")
            payload = {"verdict": "allow", "data": {"rev": 9, "complete": True, "xml": FIXTURE_XML}}
            with open(saved, "w", encoding="utf-8") as f:
                json.dump([{"type": "text", "text": "notice"}, {"type": "text", "text": json.dumps(payload)}], f)
            snapshot.main([saved, target, "--revision", "9", "--date", "2026-11-05"])
            with open(target, encoding="utf-8") as f:
                written = f.read()
            self.assertIn("(https://claude.ai/code/artifact/old), revision 9, taken 2026-11-05.", written)
            self.assertTrue(written.endswith(FIXTURE_MARKDOWN.rstrip("\n") + "\n"))


# A paged read as the read tool returns it (RR-148): the first read stops inside a table and at the document's end, each
# gap naming its count and the id it resumes from; a follow-up page names the gap's parent, opens with a gap counting
# the blocks read already, and prints its ids short after the first.
def _row(text, ident):
    return f"<row id='{ident}'><cell><paragraph><text>{text}</text></paragraph></cell></row>"


PAGED_FIRST_XML = (
    "<doc node='n' rev='9' complete='false'>"
    "<paragraph id='s1.0' heading='1'><text>Themis Fixture</text></paragraph>"
    "<table id='.10'>" + _row("H", ".11") + _row("r1", ".12") + "<gap blocks='3' cap='true' from='s1.13'/></table>"
    "<gap blocks='2' cap='true' from='s1.20'/>"
    "</doc>"
)
PAGED_ROWS_XML = (
    "<doc node='n' rev='9' parent='s1.10' complete='false'><table id='s1.10'><gap blocks='2'/>"
    + _row("r2", "s1.13") + _row("r3", ".14") + _row("r4", ".15") + "</table></doc>"
)
PAGED_BLOCKS_XML = (
    "<doc node='n' rev='9'><gap blocks='2'/>"
    "<paragraph id='s1.20'><text>After</text></paragraph><paragraph id='.21'><text>End</text></paragraph></doc>"
)
PAGED_MARKDOWN = "\n".join([
    "# Themis Fixture", "", "| H |", "|---|", "| r1 |", "| r2 |", "| r3 |", "| r4 |", "", "After", "", "End", "",
])


def _page(xml, rev=9, complete=True):
    return {"rev": rev, "complete": complete, "xml": xml}


class PagedReadTests(unittest.TestCase):
    def test_RR_148_a_two_page_read_is_merged_by_filling_its_block_gap(self):
        first = _page("<doc node='n' rev='9' complete='false'><paragraph id='a.1' heading='1'><text>T</text></paragraph>"
                      "<gap blocks='2' from='a.2'/></doc>", complete=False)
        page = _page("<doc node='n' rev='9'><gap blocks='1'/><paragraph id='a.2'><text>B</text></paragraph>"
                     "<list id='.3' kind='bullet'><listItem><paragraph><text>C</text></paragraph></listItem></list></doc>")
        self.assertEqual("# T\n\nB\n\n- C\n", snapshot.convert(snapshot.merge_pages(first, [page])))

    def test_RR_148_a_three_page_read_is_merged_filling_a_table_row_gap_and_a_block_gap_in_any_page_order(self):
        first = _page(PAGED_FIRST_XML, complete=False)
        rows, blocks = _page(PAGED_ROWS_XML, complete=False), _page(PAGED_BLOCKS_XML)
        self.assertEqual(PAGED_MARKDOWN, snapshot.convert(snapshot.merge_pages(first, [rows, blocks])))
        self.assertEqual(PAGED_MARKDOWN, snapshot.convert(snapshot.merge_pages(first, [blocks, rows])))

    def test_RR_148_a_page_that_is_itself_paged_is_filled_by_the_next_page(self):
        first = _page("<doc node='n' rev='9' complete='false'><paragraph id='a.1'><text>A</text></paragraph>"
                      "<gap blocks='3' from='a.2'/></doc>", complete=False)
        second = _page("<doc node='n' rev='9' complete='false'><gap blocks='1'/><paragraph id='a.2'><text>B</text>"
                       "</paragraph><gap blocks='2' from='a.3'/></doc>", complete=False)
        third = _page("<doc node='n' rev='9'><gap blocks='2'/><paragraph id='a.3'><text>C</text></paragraph>"
                      "<paragraph id='.4'><text>D</text></paragraph></doc>")
        self.assertEqual("A\n\nB\n\nC\n\nD\n", snapshot.convert(snapshot.merge_pages(first, [third, second])))

    def _refused(self, pages, message):
        with self.assertRaises(ValueError) as refused:
            snapshot.merge_pages(_page(PAGED_FIRST_XML, complete=False), pages)
        self.assertIn(message, str(refused.exception))

    def test_RR_148_a_page_of_another_revision_is_refused(self):
        self._refused([_page(PAGED_ROWS_XML), _page(PAGED_BLOCKS_XML, rev=10)], "revision 10")
        self._refused([_page(PAGED_ROWS_XML), _page(PAGED_BLOCKS_XML.replace("rev='9'", "rev='10'"))], "revision 10")

    def test_RR_148_a_page_of_another_document_is_refused(self):
        self._refused([_page(PAGED_ROWS_XML), _page(PAGED_BLOCKS_XML.replace("node='n'", "node='m'"))], "document node")

    def test_RR_148_a_fill_whose_count_is_not_the_gaps_is_refused(self):
        short_rows = PAGED_ROWS_XML.replace(_row("r4", ".15"), "")
        self._refused([_page(short_rows), _page(PAGED_BLOCKS_XML)], "but the gap names 3")
        extra_block = PAGED_BLOCKS_XML.replace("</doc>", "<paragraph id='.22'><text>More</text></paragraph></doc>")
        self._refused([_page(PAGED_ROWS_XML), _page(extra_block)], "but the gap names 2")

    def test_RR_148_a_page_that_does_not_start_where_its_gap_follows_is_refused(self):
        self._refused([_page(PAGED_ROWS_XML.replace("<gap blocks='2'/>", "<gap blocks='1'/>")), _page(PAGED_BLOCKS_XML)],
                      "starts after 1 blocks")

    def test_RR_148_a_gap_left_unfilled_is_refused(self):
        self._refused([_page(PAGED_ROWS_XML)], "is left")
        self._refused([_page(PAGED_BLOCKS_XML)], "is left")

    def test_RR_148_a_page_that_fills_no_gap_is_refused(self):
        stray = _page("<doc node='n' rev='9'><gap blocks='9'/><paragraph id='z.1'><text>X</text></paragraph></doc>")
        self._refused([_page(PAGED_ROWS_XML), _page(PAGED_BLOCKS_XML), stray], "page 4 fills no gap")
        complete = _page("<doc node='n' rev='9'><paragraph id='a.1'><text>A</text></paragraph></doc>")
        with self.assertRaises(ValueError):
            snapshot.merge_pages(complete, [_page(PAGED_BLOCKS_XML)])

    def test_RR_148_two_pages_that_fill_the_same_gap_are_refused(self):
        self._refused([_page(PAGED_ROWS_XML), _page(PAGED_BLOCKS_XML), _page(PAGED_BLOCKS_XML)], "both start at")

    def test_RR_148_the_command_line_merges_the_pages_given_with_page_and_refuses_a_paged_read_without_them(self):
        with tempfile.TemporaryDirectory() as directory:
            target = os.path.join(directory, "snapshot.md")
            with open(target, "w", encoding="utf-8") as f:
                f.write(HEADER + "\n# Themis Fixture\n\nOld body\n")
            paths = []
            for name, data in (("first", _page(PAGED_FIRST_XML, complete=False)),
                               ("rows", _page(PAGED_ROWS_XML, complete=False)), ("blocks", _page(PAGED_BLOCKS_XML))):
                path = os.path.join(directory, name + ".json")
                with open(path, "w", encoding="utf-8") as f:
                    json.dump([{"type": "text", "text": "notice"}, {"type": "text", "text": json.dumps({"data": data})}], f)
                paths.append(path)
            args = [target, "--revision", "9", "--date", "2026-12-16"]
            with self.assertRaises(ValueError):
                snapshot.main([paths[0]] + args)
            snapshot.main([paths[0]] + args + ["--page", paths[2], "--page", paths[1]])
            with open(target, encoding="utf-8") as f:
                written = f.read()
            self.assertIn("revision 9, taken 2026-12-16.", written)
            self.assertTrue(written.endswith(PAGED_MARKDOWN))


if __name__ == "__main__":
    unittest.main()
