"""Fixture tests for the snapshot converter (RR-141, RR-148). Run by CI: python3 -m unittest discover -s eng/snapshots."""

import json
import os
import re
import sys
import tempfile
import unittest
from unittest import mock
from xml.sax.saxutils import escape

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


def _text(text):
    return f"<text>{escape(text)}</text>"


def _p(text):
    return f"<paragraph>{_text(text)}</paragraph>"


def _convert_items(kind, *items):
    """The lines of a list whose items hold the given blocks."""
    items = "".join(f"<listItem>{item}</listItem>" for item in items)
    return snapshot.convert(f"<doc node='n' rev='1'><list kind='{kind}'>{items}</list></doc>").split("\n")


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

    def test_RR_149_an_inline_embed_is_refused_and_never_written_raw_while_a_block_embed_stays_a_diagram_line(self):
        with self.assertRaisesRegex(ValueError, "inline embed .*kind=artifact"):
            _convert_paragraph("<text>See </text><embed id='e.1' kind='artifact' name='Themis Atlas'/><text> here.</text>")
        doc = snapshot.convert("<doc node='n' rev='1'><embed id='e.2' caption='Lock order'/></doc>")
        self.assertEqual("*[Diagram in the live document: Lock order]*\n", doc)

    def test_RR_148_an_item_keeps_its_marker_whatever_its_first_child_is_and_an_empty_item_is_its_marker_alone(self):
        nested = "<list kind='bullet'><listItem>{0}</listItem><listItem>{1}</listItem></list>".format(_p("n1"), _p("n2"))
        self.assertEqual(["1. A", "2. - n1", "   - n2", "3. C", ""], _convert_items("ordered", _p("A"), nested, _p("C")))
        self.assertEqual(["1. A", "2.", "3. C", ""], _convert_items("ordered", _p("A"), "", _p("C")))
        self.assertEqual(["- > q", "  >", ""], _convert_items("bullet", f"<blockquote>{_p('q')}</blockquote>"))

    def test_RR_148_the_blocks_of_one_item_stay_apart_and_inside_the_item(self):
        self.assertEqual(["1. First", "", "   Second", "2. Next", ""], _convert_items("ordered", _p("First") + _p("Second"), _p("Next")))
        self.assertEqual(["- Text", "", "  ---", ""], _convert_items("bullet", _p("Text") + "<horizontalRule/>"))
        nested = f"<list kind='bullet'><listItem>{_p('n')}</listItem></list>"
        self.assertEqual(["1. A", "   - n", "", "   more A", ""], _convert_items("ordered", _p("A") + nested + _p("more A")))

    def test_RR_148_a_nested_list_whose_first_item_is_empty_stays_apart_from_the_paragraph_above_it(self):
        for kind, first, second in (("bullet", "-", "- n"), ("ordered", "1.", "2. n")):
            for empty in ("", "<paragraph/>"):
                nested = f"<list kind='{kind}'><listItem>{empty}</listItem><listItem>{_p('n')}</listItem></list>"
                with self.subTest(kind=kind, empty=empty):
                    self.assertEqual(["- Parent", "", "  " + first, "  " + second, ""], _convert_items("bullet", _p("Parent") + nested))

    def test_RR_148_an_element_or_text_the_converter_does_not_write_is_refused_wherever_it_stands(self):
        item, row = f"<listItem>{_p('A')}</listItem>", f"<row><cell>{_p('A')}</cell></row>"
        refused = {
            "<list> holds <pending>": f"<list kind='ordered'>{item}<pending id='x' intent='y'/>{item}</list>",
            "<listItem> holds <pending>": "<list kind='bullet'><listItem><pending/></listItem></list>",
            "<table> holds <pending>": f"<table>{row}<pending/></table>",
            "<row> holds <pending>": f"<table><row><cell>{_p('A')}</cell><pending/></row></table>",
            "<cell> holds <list>": f"<table><row><cell><list kind='bullet'>{item}</list></cell></row></table>",
            "<codeBlock> holds <hardBreak>": "<codeBlock>a<hardBreak/>b</codeBlock>",
            "<text> holds <pending>": "<codeBlock><text>a<pending/></text></codeBlock>",
            "<blockquote> holds <pending>": "<blockquote><pending/></blockquote>",
            "<doc> holds <pending>": "<pending/>",
            "<embed> holds <paragraph>": f"<embed caption='c'>{_p('A')}</embed>",
            "<horizontalRule> holds <text>": "<horizontalRule><text>a</text></horizontalRule>",
            "<mention> holds <text>": "<paragraph><mention label='A'><text>a</text></mention></paragraph>",
            "the kind 'numbered'": f"<list kind='numbered'>{item}</list>",
            "a date in the read has no value": "<paragraph><date id='d'/></paragraph>",
            "<doc> holds text of its own": "loose",
            "<list> holds text of its own": f"<list kind='bullet'>{item}loose</list>",
            "<listItem> holds text of its own": "<list kind='bullet'><listItem>loose</listItem></list>",
            "<table> holds text of its own": f"<table>{row}loose</table>",
            "<row> holds text of its own": "<table><row>loose</row></table>",
            "<cell> holds text of its own": "<table><row><cell>loose</cell></row></table>",
            "<blockquote> holds text of its own": "<blockquote>loose</blockquote>",
            "<date> holds text of its own": "<paragraph><date value='2026-11-05'>loose</date></paragraph>",
        }
        for message, xml in refused.items():
            with self.subTest(xml=xml), self.assertRaisesRegex(ValueError, message):
                snapshot.convert(f"<doc node='n' rev='1'>{xml}</doc>")

    def test_RR_148_whitespace_at_the_edge_of_a_mark_goes_outside_it(self):
        self.assertEqual("**Parties** numbered", _convert_paragraph("<bold>Parties </bold><text>numbered</text>"))
        self.assertEqual("a *b* c", _convert_paragraph("<text>a</text><italic> b </italic><text>c</text>"))
        self.assertEqual("a b", _convert_paragraph("<text>a</text><bold> </bold><text>b</text>"))
        self.assertEqual("**Parties (later)** x", _convert_paragraph("<bold>Parties </bold><bold>(later)</bold><text> x</text>"))

    def test_RR_148_a_code_span_that_starts_and_ends_with_a_space_keeps_both(self):
        self.assertEqual("a `  =  `", _convert_paragraph("<text>a </text><code> = </code>"))
        self.assertEqual("a ` =`", _convert_paragraph("<text>a </text><code> =</code>"))
        self.assertEqual("a ` ` b", _convert_paragraph("<text>a </text><code> </code><text> b</text>"))

    def test_RR_148_a_hard_break_stays_on_the_line_of_its_heading_item_or_quote(self):
        broken = "<text>x</text><hardBreak/><text>- y</text>"
        self.assertEqual("x<br>- y", _convert_paragraph(broken))
        self.assertEqual("## x<br>- y\n", snapshot.convert(f"<doc><paragraph heading='2'>{broken}</paragraph></doc>"))
        self.assertEqual(["- x<br>- y", ""], _convert_items("bullet", f"<paragraph>{broken}</paragraph>"))
        self.assertEqual(["> x<br>- y", ">"], snapshot.convert(
            f"<doc><blockquote><paragraph>{broken}</paragraph></blockquote></doc>").split("\n"))
        self.assertEqual("**a**<br>b", _convert_paragraph("<bold>a<hardBreak/></bold><text>b</text>"))
        with self.assertRaisesRegex(ValueError, "code span .* holds a line break"):
            _convert_paragraph("<code>a<hardBreak/>b</code>")

    def test_RR_148_a_leading_block_marker_in_prose_is_escaped_in_a_paragraph_and_an_item(self):
        for text, expected in (("- a", "\\- a"), ("+ a", "\\+ a"), ("* a", "\\* a"), ("-", "\\-"), ("2026. A year", "2026\\. A year"),
                               ("1) a", "1\\) a"), ("# a", "\\# a"), ("> a", "\\> a"), ("---", "\\---"), ("~~~ a", "\\~~~ a"),
                               ("``` a", "\\``` a"), ("_ _ _", "\\_ _ _")):
            with self.subTest(text=text):
                self.assertEqual(expected, _convert_paragraph(_text(text)))
                self.assertEqual(["- " + expected, ""], _convert_items("bullet", f"<paragraph>{_text(text)}</paragraph>"))
        for text in ("-a", "2026.5 a", "#1 a", "a - b", "1234567890. a"):
            with self.subTest(text=text):
                self.assertEqual(text, _convert_paragraph(_text(text)))
        self.assertEqual("**a** - b", _convert_paragraph("<bold>a</bold><text> - b</text>"))
        self.assertEqual("## 1. Scope\n", snapshot.convert("<doc><paragraph heading='2'><text>1. Scope</text></paragraph></doc>"))

    def test_RR_148_asterisks_are_escaped_where_they_pair_up_and_a_lone_one_is_not(self):
        for text, expected in (("cost a*b and c*d", "cost a\\*b and c\\*d"), ("a **b** c", "a \\*\\*b\\*\\* c")):
            with self.subTest(text=text):
                self.assertEqual(expected, _convert_paragraph(_text(text)))
        for text in ("Outbox:Relay:*, step 9", "5 * 6 * 7", "a*b"):
            with self.subTest(text=text):
                self.assertEqual(text, _convert_paragraph(_text(text)))
        # The pair counts across runs of one paragraph; what stands in a code span neither counts nor is escaped.
        self.assertEqual("a\\*b `x*y` c\\*d", _convert_paragraph("<text>a*b </text><code>x*y</code><text> c*d</text>"))
        self.assertEqual("a*b `x*y`", _convert_paragraph("<text>a*b </text><code>x*y</code>"))

    def test_RR_148_underscores_are_escaped_where_they_pair_up_and_those_in_names_are_not(self):
        for text, expected in (("an _id_ here", "an \\_id\\_ here"),):
            with self.subTest(text=text):
                self.assertEqual(expected, _convert_paragraph(_text(text)))
        for text in ("posting_rule_id and party_role_id", "_UPDATED, _BLOCKED", "a _b"):
            with self.subTest(text=text):
                self.assertEqual(text, _convert_paragraph(_text(text)))

    def test_RR_148_backticks_are_escaped_where_they_pair_up_and_a_lone_run_is_not(self):
        for text, expected in (("a `b` c", "a \\`b\\` c"),):
            with self.subTest(text=text):
                self.assertEqual(expected, _convert_paragraph(_text(text)))
        for text in ("a ` b", "uses ``` and a `"):
            with self.subTest(text=text):
                self.assertEqual(text, _convert_paragraph(_text(text)))

    def test_RR_148_a_bracket_is_escaped_where_it_would_start_a_link_and_a_lone_one_is_not(self):
        for text, expected in (("see [x](y)", "see \\[x](y)"), ("see [a [b]](x) c", "see \\[a \\[b]](x) c"),
                               ("see [a [b] c](x)", "see \\[a \\[b] c](x)"), ("[Accept]: yes", "\\[Accept]: yes")):
            with self.subTest(text=text):
                self.assertEqual(expected, _convert_paragraph(_text(text)))
        for text in ("[Accept]", "a [b] (c)", "see [Accept]: yes", "[a [b]]"):
            with self.subTest(text=text):
                self.assertEqual(text, _convert_paragraph(_text(text)))

    def test_RR_148_the_pair_is_looked_for_in_bold_italic_and_link_text_too(self):
        for tag, attributes, start, end in (("bold", "", "**", "**"), ("italic", "", "*", "*"), ("link", " href='u'", "[", "](u)")):
            with self.subTest(tag=tag):
                self.assertEqual(f"{start}\\_a{end} b\\_", _convert_paragraph(f"<{tag}{attributes}>_a</{tag}><text> b_</text>"))

    def test_RR_148_prose_from_a_mention_is_escaped_with_its_paragraph(self):
        pair = "<text>_a_ </text>"
        self.assertEqual("\\_a\\_ b\\_c", _convert_paragraph(pair + "<mention label='@b_c'/>"))
        self.assertEqual("\\_a\\_ b\\_c", _convert_paragraph(pair + "<mention name='b_c'/>"))
        with mock.patch.dict(snapshot.DOCUMENTS, {"d-1": "b_c"}):
            self.assertEqual("\\_a\\_ b\\_c", _convert_paragraph(pair + "<mention ref='project/d-1'/>"))

    def test_RR_148_known_limits_are_written_as_they_are(self):
        self.assertEqual("## Issue #\n", snapshot.convert("<doc><paragraph heading='2'><text>Issue #</text></paragraph></doc>"))
        self.assertEqual(["- --", ""], _convert_items("bullet", _p("--")))
        self.assertEqual(["- ---", ""], _convert_items("bullet", "<horizontalRule/>"))
        inner = "<list kind='bullet'><listItem/></list>"
        self.assertEqual(["- - -", ""], _convert_items("bullet", f"<list kind='bullet'><listItem>{inner}</listItem></list>"))
        chip = "<dropdown enum='e' index='0'>Decided</dropdown>"
        self.assertEqual("[Decided](D-74)", _convert_paragraph(chip + "<text>(D-74)</text>"))
        self.assertEqual("[Decided]: yes", _convert_paragraph(chip + "<text>: yes</text>"))
        for text in ("a \\. b", "&copy; 2026", "~~a~~"):
            with self.subTest(text=text):
                self.assertEqual(text, _convert_paragraph(_text(text)))
        quote, items = f"<blockquote>{_p('a')}</blockquote>", f"<list kind='bullet'><listItem>{_p('a')}</listItem></list>"
        self.assertEqual("> a\n>\n> a\n>", snapshot.convert(f"<doc>{quote}{quote}</doc>"))
        self.assertEqual("- a\n\n- a\n", snapshot.convert(f"<doc>{items}{items}</doc>"))

    def test_RR_148_a_known_document_mention_is_written_with_its_mapped_name_whatever_title_the_read_carries(self):
        for title in ("Themis Foundation Design", "Jozen ERP Foundation Design", "Themis Found", ""):
            with self.subTest(title=title):
                self.assertEqual(
                    "See Themis Foundation Design.",
                    _convert_paragraph("<text>See </text><mention ref='project/51f4caaa-2d53-4cc2-b486-0be0a7366534' "
                                       f"title='{title}'/><text>.</text>"))

    def test_RR_148_an_unknown_document_mention_is_refused_naming_its_ref_even_with_a_title(self):
        with self.assertRaises(ValueError) as refused:
            _convert_paragraph("<mention ref='project/00000000-0000-0000-0000-000000000000' title='Some Document'/>")
        self.assertIn("project/00000000-0000-0000-0000-000000000000", str(refused.exception))

    def test_RR_148_a_mention_of_another_ref_kind_is_refused_naming_its_ref_unless_it_has_a_label_or_name(self):
        with self.assertRaises(ValueError) as refused:
            _convert_paragraph("<mention ref='file/a305237f-42a0' title='Tab'/>")
        self.assertIn("file/a305237f-42a0", str(refused.exception))
        self.assertEqual("Tab", _convert_paragraph("<mention ref='file/a305237f-42a0' name='Tab'/>"))
        with self.assertRaises(ValueError):
            _convert_paragraph("<mention title='Title only'/>")

    def test_RR_148_a_person_mention_takes_its_label_then_its_name_strips_the_at_and_is_escaped(self):
        self.assertEqual("Label", _convert_paragraph("<mention label='@Label' name='Name' title='Title'/>"))
        self.assertEqual("Name", _convert_paragraph("<mention user='u_1' name='@Name' title='Title'/>"))
        self.assertEqual("A \\<b> B", _convert_paragraph("<mention name='A &lt;b&gt; B'/>"))

    def test_RR_148_a_mention_whose_label_or_name_is_only_an_at_sign_is_refused_naming_its_ref(self):
        for attribute in ("label", "name"):
            with self.subTest(attribute=attribute), self.assertRaisesRegex(ValueError, "user/1"):
                _convert_paragraph(f"<text>a</text><mention ref='user/1' {attribute}='@'/><text>b</text>")
        self.assertEqual("Name", _convert_paragraph("<mention ref='user/1' label='@' name='@Name'/>"))

    def test_RR_148_the_map_holds_exactly_the_document_links_in_claude_md_with_the_same_names(self):
        links = _claude_md_document_links()
        self.assertGreaterEqual(len(links), 6)
        self.assertEqual(links, snapshot.DOCUMENTS)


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

    def test_RR_148_a_date_that_is_not_a_real_day_written_as_yyyy_mm_dd_is_refused(self):
        current = HEADER + "\n# Themis Fixture\n\nOld body\n"
        for date in ("05.11.2026", "2026-13-01", "2026-02-30", "20261105", "2026-W45-4", "2026-11-5", ""):
            with self.subTest(date=date), self.assertRaises(ValueError):
                snapshot.write_snapshot(current, FIXTURE_MARKDOWN, 9, date)

    def test_RR_148_a_revision_line_whose_date_is_malformed_is_refused_rather_than_rewritten_in_part(self):
        for taken in ("05.11.2026.", "2026-01-01.11.2026.", "2026-01-01. More"):
            current = HEADER.replace("taken 2026-01-01.", "taken " + taken) + "\n# Themis Fixture\n\nOld body\n"
            with self.subTest(taken=taken), self.assertRaisesRegex(ValueError, "no revision line"):
                snapshot.write_snapshot(current, FIXTURE_MARKDOWN, 9, "2026-11-05")

    def test_RR_148_a_saved_read_without_a_json_text_is_refused_naming_its_file(self):
        with tempfile.TemporaryDirectory() as directory:
            saved = os.path.join(directory, "notice.json")
            with open(saved, "w", encoding="utf-8") as f:
                json.dump([{"type": "text", "text": "notice only"}], f)
            with self.assertRaisesRegex(ValueError, "notice.json holds no text element with a JSON object"):
                snapshot.load_read(saved)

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


FIXTURES = os.path.join(os.path.dirname(os.path.abspath(__file__)), "fixtures")
SPEC_PAGES = [os.path.join(FIXTURES, f"spec-rev283-page{n}.json") for n in (1, 2, 3)]
SPEC_420_PAGES = [os.path.join(FIXTURES, f"spec-rev420-page{n}.json") for n in (1, 2, 3, 4, 5)]

SPEC_420_MARKDOWN = "\n".join([
    "# Themis Phase 0 Specification",
    "",
    "2026-10-08 · Sebastian Hansson",
    "",
    "This spec turns the kernel in Themis Foundation Design into buildable detail: the attributes of every kernel entity, a state machine for every kernel and sales-side document type in Phases 0 to 2 (purchasing documents follow in the Phase 1 purchasing specification), and the posting profile that maps each posting event to accounts. Claude Code builds the kernel from it. Rule IDs (P-, R-, D-) refer to the foundation doc unless this spec introduces them.",
    "",
    "**OpenItem** and **Settlement**",
    "",
    "| Entity | Attribute | Type | Req | Rule |",
    "|---|---|---|---|---|",
    "| OpenItem | `company_id`, `party_role_id` | references | Y |  |",
    "| OpenItem | `side` | Enum: Receivable, Payable | Y | Payable from Phase 2. |",
    "",
    "A credit note uses the exchange rate of the invoice it credits, so crediting never creates an exchange difference.",
    "",
    "**Reservation**",
    "",
    "**Decisions**",
    "",
    "| ID | Decision | Status |",
    "|---|---|---|",
    "| D-14 | Product name: Themis, with Jozen as the working brand | Decided 2026-10-08; no trademark check before going public (owner, 2026-10-18; foundation decision log) |",
    "| D-15 | Journal amounts are signed, debit positive, instead of separate debit and credit columns | Decided (foundation decision log) |",
    "| D-16 | Type-specific header fields live in one-to-one extension tables, not JSON | Decided (foundation decision log) |",
    "",
    "**Open questions for the next round**",
    "",
    "- Price lookup when the order unit has no price line: convert from the base-unit price, or reject?",
    "- Should receiving a return offer to create the credit note in the same step?",
    "- VAT treatment of payment differences above a few kronor, if the tolerance is ever raised.",
    "- Year-end result transfer and opening balances for a new fiscal year (needed before the first year closes).",
    "- Party numbers, settled 2026-10-19: Party.party_number comes from an installation-level NumberSeries, one whose company is empty (see NumberSeries).",
])


def _claude_md_document_links():
    """Name by document id for each link in CLAUDE.md's "Live planning documents" and "Reference only" lists whose id
    is a document (project) id, a UUID; the Atlas link is a published page, not a document."""
    with open(os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "..", "CLAUDE.md"), encoding="utf-8") as f:
        text = f.read()
    section = text[text.index("## Live planning documents"):]
    section = section[:section.index("\n## ", 1)]
    link = re.compile(r"^- (.+?): https://claude\.ai/(?:code/)?artifact/([0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12})\b")
    return {m.group(2): m.group(1) for m in map(link.match, section.split("\n")) if m}


def _spec_reads():
    return [snapshot._load_data(path) for path in SPEC_PAGES]


def _page_of(xml):
    return {"rev": int(snapshot.ET.fromstring(xml).get("rev")), "complete": "gap" not in xml, "xml": xml}


def _with_xml(read, old, new, count=1):
    xml = read["xml"]
    assert xml.count(old) == count, (old, xml.count(old))
    return dict(read, xml=xml.replace(old, new))


# The real paged read of Phase 0 Specification rev 283, trimmed (RR-148): the first read stops in a table
# (<gap blocks='3'/>, three rows) and at the document's end; page 2 fills the table, page 3 the document.
class PagedReadTests(unittest.TestCase):
    def test_RR_148_the_real_three_page_read_is_merged_filling_a_table_row_gap_and_a_block_gap(self):
        first, rows, blocks = _spec_reads()
        merged = snapshot.merge_pages(first, [rows, blocks])
        root = snapshot.ET.fromstring(merged)
        self.assertIsNone(root.find(".//gap"))
        self.assertEqual(6 + 7, len(root))  # the 6 top-level blocks read first, then the 7 of page 3
        self.assertEqual(3 + 3, len(root[5]))  # the table's 3 rows read first, then the 3 rows of page 2
        markdown = snapshot.convert(merged)
        self.assertIn("This spec turns the kernel in Themis Foundation Design", markdown)
        self.assertIn("| `source_line_id` | → DocumentLine | Y | The sales order line. |", markdown)
        self.assertIn("A reservation is a claim, not a ledger entry", markdown)
        self.assertLess(markdown.index("Only when a specific lot is promised."), markdown.index("`source_line_id`"))

    def test_RR_148_a_two_page_read_is_merged(self):
        first, _, blocks = _spec_reads()
        first = _with_xml(first, "<gap blocks='3' cap='true' from='mg02r038kzp.25606'/>", "")
        self.assertIsNone(snapshot.ET.fromstring(snapshot.merge_pages(first, [blocks])).find(".//gap"))

    def test_RR_148_a_gap_counts_the_immediate_children_of_its_parent_not_their_descendants(self):
        first, rows, blocks = _spec_reads()
        descendants = sum(1 for block in list(snapshot.ET.fromstring(blocks["xml"]))[1:] for _ in block.iter())
        first = _with_xml(first, "<gap blocks='7' ", f"<gap blocks='{descendants}' ")
        with self.assertRaisesRegex(ValueError, "with 7 children, but the gap names"):
            snapshot.merge_pages(first, [rows, blocks])

    def _refused(self, message, pages=None, first=None):
        reads = _spec_reads()
        with self.assertRaisesRegex(ValueError, message):
            snapshot.merge_pages(first or reads[0], reads[1:] if pages is None else pages)

    def test_RR_148_a_page_of_another_revision_is_refused(self):
        first, rows, blocks = _spec_reads()
        self._refused("page 3 is of revision 284", [rows, dict(blocks, rev=284)])
        self._refused("page 2 is of revision", [_with_xml(rows, "rev='283'", "rev='284'"), blocks])

    def test_RR_148_a_page_of_another_document_is_refused(self):
        first, rows, blocks = _spec_reads()
        self._refused("document node", [rows, _with_xml(blocks, "node='a6a62da8-b8b5'", "node='other'")])

    def test_RR_148_a_fill_whose_count_is_not_the_gaps_is_refused(self):
        first, rows, blocks = _spec_reads()
        self._refused("with 3 children, but the gap names 4", first=_with_xml(first, "<gap blocks='3' ", "<gap blocks='4' "))
        self._refused("with 7 children, but the gap names 6", first=_with_xml(first, "<gap blocks='7' ", "<gap blocks='6' "))

    def test_RR_148_a_page_whose_leading_gap_does_not_match_its_gaps_position_is_refused(self):
        first, rows, blocks = _spec_reads()
        self._refused("counts 5 children before it", [rows, _with_xml(blocks, "<gap blocks='6'/>", "<gap blocks='5'/>")])

    def test_RR_148_pages_out_of_order_are_refused(self):
        first, rows, blocks = _spec_reads()
        self._refused("give the pages in the order they were read", [blocks, rows])

    def test_RR_148_a_gap_left_is_refused(self):
        first, rows, blocks = _spec_reads()
        self._refused("is left", [rows])
        self._refused("give the pages in the order", [blocks])

    def test_RR_148_a_page_not_used_is_refused(self):
        first, rows, blocks = _spec_reads()
        self._refused("page 4 fills no gap", [rows, blocks, blocks])

    def test_RR_148_a_gap_with_a_missing_or_unknown_attribute_is_refused(self):
        first, rows, blocks = _spec_reads()
        for old, new in (("cap='true' from='mg02r038kzp.25606'", "from='mg02r038kzp.25606'"),
                         ("cap='true' from='mg02r038kzp.25606'", "cap='true' rows='3' from='mg02r038kzp.25606'"),
                         ("<gap blocks='3' cap='true' ", "<gap cap='true' ")):
            with self.subTest(new=new):
                self._refused("a real read gives", first=_with_xml(first, old, new))
        self._refused("a real read gives", [_with_xml(rows, "<gap blocks='3'/>", "<gap blocks='3' from='x.1'/>"), blocks])

    def test_RR_148_a_gap_that_is_not_the_last_child_of_its_parent_is_refused(self):
        first = _page_of("<doc node='n' rev='1' complete='false'><paragraph id='a.1'><text>A</text></paragraph>"
                         "<gap blocks='2' cap='true' from='a.2'/><paragraph id='a.3'><text>C</text></paragraph></doc>")
        page = _page_of("<doc node='n' rev='1'><gap blocks='1'/><paragraph id='a.2'><text>B</text></paragraph>"
                        "<paragraph id='a.3'><text>C</text></paragraph></doc>")
        with self.assertRaisesRegex(ValueError, "not the last child"):
            snapshot.merge_pages(first, [page])
        first, rows, blocks = _spec_reads()
        self._refused("not the last child", first=_with_xml(
            first, "from='mg02r038kzp.25606'/></table>",
            "from='mg02r038kzp.25606'/><row id='x.1'><cell><paragraph><text>X</text></paragraph></cell></row></table>"))

    def test_RR_148_a_page_that_repeats_an_id_already_read_is_refused(self):
        first = _page_of("<doc node='n' rev='1' complete='false'><paragraph id='a.1'><text>A</text></paragraph>"
                         "<gap blocks='2' cap='true' from='a.2'/></doc>")
        page = _page_of("<doc node='n' rev='1'><gap blocks='1'/><paragraph id='a.2'><text>B</text></paragraph>"
                        "<paragraph id='a.1'><text>A</text></paragraph></doc>")
        with self.assertRaisesRegex(ValueError, "repeats ids the merged read already holds: a.1"):
            snapshot.merge_pages(first, [page])
        first, rows, blocks = _spec_reads()
        repeated = _with_xml(blocks, "<paragraph id='.25961'", "<paragraph id='.25465'")
        self._refused("repeats ids", [rows, repeated])

    def test_RR_148_a_read_or_page_without_a_document_node_is_refused(self):
        first = _page_of("<doc rev='1' complete='false'><paragraph id='a.1'><text>A</text></paragraph>"
                         "<gap blocks='1' cap='true' from='b.1'/></doc>")
        page = _page_of("<doc rev='1'><gap blocks='1'/><paragraph id='b.1'><text>OTHER</text></paragraph></doc>")
        with self.assertRaisesRegex(ValueError, "names no document node"):
            snapshot.merge_pages(first, [page])
        first, rows, blocks = _spec_reads()
        self._refused("document node", [rows, _with_xml(blocks, " node='a6a62da8-b8b5'", "")])

    def test_RR_148_what_no_real_read_has_shown_is_refused(self):
        first, rows, blocks = _spec_reads()
        two_under_one = _with_xml(first, "<gap blocks='7' ", "<gap blocks='1' cap='true' from='x.1'/><gap blocks='7' ")
        self._refused("two gaps under one parent", first=two_under_one)
        nested = _with_xml(blocks, "</doc>", "<paragraph id='.99999'><gap blocks='1' cap='true' from='x.1'/>"
                                             "<gap blocks='1' cap='true' from='x.2'/></paragraph></doc>")
        self._refused("page 3 has two gaps under one parent", [rows, nested])

    def test_RR_149_a_page_that_does_not_start_at_the_gaps_from_id_is_refused(self):
        first = _page_of("<doc node='n' rev='1' complete='false'><paragraph id='a.1'><text>A</text></paragraph>"
                         "<gap blocks='1' cap='true' from='a.2'/></doc>")
        page = _page_of("<doc node='n' rev='1'><gap blocks='1'/><paragraph id='a.3'><text>C</text></paragraph></doc>")
        with self.assertRaisesRegex(ValueError, "does not start at 'a.2'"):
            snapshot.merge_pages(first, [page])
        first, rows, blocks = _spec_reads()
        self._refused("does not start at 'mg02r038kzp.25606'", [_with_xml(rows, "<row id='.25606'", "<row id='.25607x'"), blocks])

    def test_RR_149_a_page_that_names_a_parent_but_does_not_hold_it_alone_is_refused(self):
        first, rows, blocks = _spec_reads()
        beside = _with_xml(rows, "</table></doc>", "</table><paragraph id='.99998'><text>X</text></paragraph></doc>")
        self._refused("names parent 'mg02r038kzp.25465' but does not hold it alone", [beside, blocks])
        other = _with_xml(rows, "<table id='mg02r038kzp.25465'", "<table id='mg02r038kzp.99997'")
        self._refused("does not hold it alone", [other, blocks])

    def test_RR_149_a_short_id_with_no_full_id_above_it_is_refused_in_the_read_and_in_a_page(self):
        first = _page_of("<doc node='n' rev='1' complete='false'><paragraph id='.1'><text>A</text></paragraph>"
                         "<gap blocks='1' cap='true' from='a.2'/></doc>")
        page = _page_of("<doc node='n' rev='1'><gap blocks='1'/><paragraph id='a.2'><text>B</text></paragraph></doc>")
        with self.assertRaisesRegex(ValueError, "short id '.1' has no full id above it"):
            snapshot.merge_pages(first, [page])
        first = _page_of("<doc node='n' rev='1' complete='false'><paragraph id='a.1'><text>A</text></paragraph>"
                         "<gap blocks='1' cap='true' from='a.2'/></doc>")
        page = _page_of("<doc node='n' rev='1'><gap blocks='1'/><paragraph id='.2'><text>B</text></paragraph></doc>")
        with self.assertRaisesRegex(ValueError, "short id '.2' has no full id above it"):
            snapshot.merge_pages(first, [page])

    def test_RR_148_the_command_line_merges_the_pages_in_order_and_checks_every_reads_revision(self):
        with tempfile.TemporaryDirectory() as directory:
            target = os.path.join(directory, "snapshot.md")
            with open(target, "w", encoding="utf-8") as f:
                f.write(HEADER.replace("Themis Fixture", "Themis Phase 0 Specification")
                        + "\n# Themis Phase 0 Specification\n\nOld body\n")
            first, rows, blocks = SPEC_PAGES
            args = [target, "--revision", "283", "--date", "2026-12-16"]
            with self.assertRaisesRegex(ValueError, "not complete"):
                snapshot.main([first] + args)
            with self.assertRaisesRegex(ValueError, "the first read is of revision 283 .XML 283., not 284"):
                snapshot.main([first, target, "--revision", "284", "--date", "2026-12-16", "--page", rows, "--page", blocks])
            snapshot.main([first] + args + ["--page", rows, "--page", blocks])
            with open(target, encoding="utf-8") as f:
                written = f.read()
            self.assertIn("revision 283, taken 2026-12-16.", written)
            self.assertIn("Themis Foundation Design", written)
            self.assertNotIn("project/", written)

    def test_RR_148_a_single_read_must_match_the_revision_in_its_xml_too(self):
        with tempfile.TemporaryDirectory() as directory:
            target = os.path.join(directory, "snapshot.md")
            with open(target, "w", encoding="utf-8") as f:
                f.write(HEADER + "\n# Themis Fixture\n\nOld body\n")
            read = os.path.join(directory, "read.json")
            with open(read, "w", encoding="utf-8") as f:
                json.dump({"data": {"rev": 9, "complete": True, "xml": FIXTURE_XML.replace("rev='9'", "rev='8'")}}, f)
            with self.assertRaisesRegex(ValueError, "XML 8"):
                snapshot.main([read, target, "--revision", "9", "--date", "2026-12-16"])


# The real paged read of Phase 0 Specification rev 420, trimmed (RR-148): five pages, since page 3, which fills the
# document's end, is itself cut. It leaves one gap in a table (page 4 fills it) and one at the document's end (page 5).
class CutPageTests(unittest.TestCase):
    def _reads(self):
        return [snapshot._load_data(path) for path in SPEC_420_PAGES]

    def _refused(self, message, reads):
        with self.assertRaisesRegex(ValueError, message):
            snapshot.merge_pages(reads[0], reads[1:])

    def test_RR_148_the_real_five_page_read_with_a_cut_page_is_merged_as_its_expected_markdown(self):
        reads = self._reads()
        merged = snapshot.merge_pages(reads[0], reads[1:])
        self.assertIsNone(snapshot.ET.fromstring(merged).find(".//gap"))
        self.assertEqual(SPEC_420_MARKDOWN, snapshot.convert(merged).rstrip("\n"))

    def test_RR_148_the_command_line_writes_the_snapshot_from_a_read_with_a_cut_page(self):
        with tempfile.TemporaryDirectory() as directory:
            target = os.path.join(directory, "snapshot.md")
            with open(target, "w", encoding="utf-8") as f:
                f.write(HEADER + "\n# Themis Phase 0 Specification\n\nOld body\n")
            args = [SPEC_420_PAGES[0], target, "--revision", "420", "--date", "2026-12-23"]
            snapshot.main(args + [arg for page in SPEC_420_PAGES[1:] for arg in ("--page", page)])
            with open(target, encoding="utf-8") as f:
                self.assertTrue(f.read().endswith("\n" + SPEC_420_MARKDOWN + "\n"))

    def test_RR_149_the_gaps_a_cut_page_leaves_are_filled_before_the_gaps_that_were_open_after_it(self):
        def item(name):
            return f"<listItem id='{name}'>{_p(name)}</listItem>"

        def gap(blocks, start):
            return f"<gap blocks='{blocks}' cap='true' from='{start}'/>"

        def page(inner, parent=""):
            return _page_of(f"<doc node='n' rev='1'{parent}>{inner}</doc>")

        # Page 2 fills the list's gap while the document's gap is still open, and is itself cut inside the list.
        first = page(f"<list id='l.0' kind='bullet'>{item('i.1')}{gap(3, 'i.2')}</list>{gap(1, 'p.1')}")
        cut = page(f"<list id='l.0' kind='bullet'><gap blocks='1'/>{item('i.2')}{gap(2, 'i.3')}</list>", " parent='l.0'")
        rest = page(f"<list id='l.0' kind='bullet'><gap blocks='2'/>{item('i.3')}{item('i.4')}</list>", " parent='l.0'")
        end = page("<gap blocks='1'/><paragraph id='p.1'><text>End</text></paragraph>")
        merged = snapshot.merge_pages(first, [cut, rest, end])
        self.assertEqual(["- i.1", "- i.2", "- i.3", "- i.4", "", "End", ""], snapshot.convert(merged).split("\n"))
        self._refused("page 3 fills under the document.*give the pages in the order they were read", [first, cut, end, rest])

    def test_RR_148_a_gap_a_cut_page_leaves_that_no_later_page_fills_is_refused(self):
        reads = self._reads()
        self._refused("a gap of 3 from 'mg02r038kzp.53008' is left", reads[:3])
        self._refused("a gap of 2 from 'mg02r038kzp.53908' is left", reads[:4])

    def test_RR_148_the_pages_after_a_cut_page_out_of_order_are_refused(self):
        first, rows, cut, inner, end = self._reads()
        self._refused("page 4 fills under the document.*give the pages in the order they were read", [first, rows, cut, end, inner])
        self._refused("page 3 fills under mg02r038kzp.52984.*give the pages in the order", [first, rows, inner, cut, end])

    def test_RR_148_a_page_after_a_cut_page_of_another_revision_is_refused(self):
        first, rows, cut, inner, end = self._reads()
        self._refused("page 4 is of revision 421", [first, rows, cut, dict(inner, rev=421), end])
        self._refused("page 5 is of revision", [first, rows, cut, inner, _with_xml(end, "rev='420'", "rev='421'")])

    def test_RR_148_a_page_left_over_after_a_cut_page_is_refused(self):
        reads = self._reads()
        self._refused("page 6 fills no gap", reads + reads[-1:])

    def test_RR_148_the_counts_of_a_cut_page_must_add_up(self):
        first, rows, cut, inner, end = self._reads()
        self._refused("page 3 fills the gap .* with 7 children, but the gap names 6", [first, rows, _with_xml(
            cut, "<gap blocks='2' cap", "<gap blocks='3' cap"), inner, end])
        self._refused("page 4 fills the gap .* with 3 children, but the gap names 4", [first, rows, _with_xml(
            cut, "<gap blocks='3' cap", "<gap blocks='4' cap"), inner, end])
        self._refused("page 5 counts 8 children before it, but its gap follows 9", [first, rows, cut, inner, _with_xml(
            end, "<gap blocks='9'/>", "<gap blocks='8'/>")])

    def test_RR_148_a_gap_a_cut_page_leaves_must_look_like_a_first_reads_gap(self):
        first, rows, cut, inner, end = self._reads()
        self._refused("page 3 has a gap with attributes", [first, rows, _with_xml(
            cut, "<gap blocks='3' cap='true' ", "<gap blocks='3' "), inner, end])
        self._refused("not the last child", [first, rows, _with_xml(
            cut, "from='mg02r038kzp.53908'/>", "from='mg02r038kzp.53908'/><paragraph id='.99999'/>"), inner, end])


if __name__ == "__main__":
    unittest.main()
