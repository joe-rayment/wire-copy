#!/usr/bin/env python3
"""Generates board-memo.docx and strategy-deck.pptx, the fixtures for `parse-document`.

Needs python-docx and python-pptx (pip3 install --target <scratch> python-docx python-pptx,
then PYTHONPATH=<scratch>). Run: python3 make_office.py [output directory]
Canary strings: ZQXCANARY-TITLE in the title, ZQXCANARY-BODY-NN in body text. Furniture
(must NOT reach the reader's output): header/footer text, page numbers, DELETEDTEXT, the
text box repeated on every slide, slide-number / footer / date placeholders.
"""
import copy
import io
import sys
import zipfile
from pathlib import Path

from docx import Document
from docx.oxml import parse_xml
from docx.oxml.ns import nsdecls, qn
from pptx import Presentation
from pptx.util import Inches

OUT = Path(sys.argv[1]) if len(sys.argv) > 1 else Path(__file__).parent


def fld(par, code):
    """A real complex field: begin, instruction, separate, cached result, end."""
    for kind in ("begin", "instr", "separate", "result", "end"):
        r = par.add_run()
        if kind == "instr":
            r._r.append(parse_xml(f'<w:instrText {nsdecls("w")} xml:space="preserve"> {code} </w:instrText>'))
        elif kind == "result":
            r.text = "7"
        else:
            r._r.append(parse_xml(f'<w:fldChar {nsdecls("w")} w:fldCharType="{kind}"/>'))


def style_names(d):
    return [s.name for s in d.styles]


def make_docx(path):
    d = Document()
    sec = d.sections[0]
    sec.header.paragraphs[0].text = "Meridian Holdings — Board Memorandum"
    foot = sec.footer.paragraphs[0]
    foot.add_run("Privileged & Confidential — Page ")
    fld(foot, "PAGE")
    foot.add_run(" of ")
    fld(foot, "NUMPAGES")

    d.core_properties.title = "Board memorandum (core title)"
    d.add_paragraph("ZQXCANARY-TITLE Annual Capital Plan", style="Title")

    from docx.enum.style import WD_STYLE_TYPE
    for name in ("TOC Heading", "TOC 1"):
        if name not in style_names(d):
            d.styles.add_style(name, WD_STYLE_TYPE.PARAGRAPH)
    names = style_names(d)
    d.add_paragraph("Contents", style="TOC Heading" if "TOC Heading" in names else None)
    for t, p in [("Summary", 1), ("Figures", 2), ("Decision", 3)]:
        par = d.add_paragraph(style="TOC 1" if "TOC 1" in names else None)
        par.add_run(f"{t}\t{p}")

    d.add_heading("Summary", level=1)
    d.add_paragraph("ZQXCANARY-BODY-01 The board is asked to approve the capital plan for the coming year.")
    p = d.add_paragraph("ZQXCANARY-BODY-02 Spending will ")
    p._p.append(parse_xml(f'<w:del {nsdecls("w")} w:id="90" w:author="a" w:date="2026-01-01T00:00:00Z"><w:r><w:delText>DELETEDTEXT</w:delText></w:r></w:del>'))
    p._p.append(parse_xml(f'<w:ins {nsdecls("w")} w:id="91" w:author="a" w:date="2026-01-01T00:00:00Z"><w:r><w:t>rise by four percent</w:t></w:r></w:ins>'))
    p.add_run(" over the plan period.")
    p.add_run("")._r.append(parse_xml(f'<w:footnoteReference {nsdecls("w")} w:id="2"/>'))

    d.add_heading("Figures", level=1)
    for n, text in enumerate(["Replace the northern depot", "Retire two ageing vessels", "Fund the pension buy-in"], start=3):
        par = d.add_paragraph(f"ZQXCANARY-BODY-{n:02d} {text}.")
        par._p.get_or_add_pPr().append(parse_xml(f'<w:numPr {nsdecls("w")}><w:ilvl w:val="0"/><w:numId w:val="1"/></w:numPr>'))
    t = d.add_table(rows=3, cols=3)
    for r, row in enumerate([("Item", "Cost", "Year"), ("Depot", "4.1m", "2027"), ("Vessels", "9.8m", "2028")]):
        for c, v in enumerate(row):
            t.cell(r, c).text = v

    d.add_heading("Decision", level=2)
    d.add_paragraph("ZQXCANARY-BODY-06 The committee recommends approval, subject to the notes below.")
    buf = io.BytesIO()
    d.save(buf)
    add_footnotes(buf.getvalue(), path)


def add_footnotes(data, path):
    """python-docx has no footnotes: add the part by hand."""
    notes = (f'<?xml version="1.0" encoding="UTF-8" standalone="yes"?><w:footnotes {nsdecls("w")}>'
             '<w:footnote w:type="separator" w:id="0"><w:p><w:r><w:separator/></w:r></w:p></w:footnote>'
             '<w:footnote w:type="continuationSeparator" w:id="1"><w:p><w:r><w:continuationSeparator/></w:r></w:p></w:footnote>'
             '<w:footnote w:id="2"><w:p><w:r><w:footnoteRef/></w:r><w:r><w:t xml:space="preserve"> ZQXCANARY-BODY-07 Figures are in nominal pounds.</w:t></w:r></w:p></w:footnote>'
             '</w:footnotes>')
    with zipfile.ZipFile(io.BytesIO(data)) as zin, zipfile.ZipFile(path, "w", zipfile.ZIP_DEFLATED) as zout:
        for item in zin.infolist():
            raw = zin.read(item.filename)
            if item.filename == "[Content_Types].xml":
                raw = raw.replace(b"</Types>", b'<Override PartName="/word/footnotes.xml" ContentType="application/vnd.openxmlformats-officedocument.wordprocessingml.footnotes+xml"/></Types>')
            elif item.filename == "word/_rels/document.xml.rels":
                raw = raw.replace(b"</Relationships>", b'<Relationship Id="rIdFn1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/footnotes" Target="footnotes.xml"/></Relationships>')
            zout.writestr(item, raw)
        zout.writestr("word/footnotes.xml", notes)


def clone_placeholder(slide, layout, ph_type, text):
    """Instantiate a layout's slide-number / footer / date placeholder on the slide."""
    for ph in layout.placeholders:
        if str(ph.placeholder_format.type).startswith(ph_type):
            el = copy.deepcopy(ph._element)
            el.nvSpPr.cNvPr.set("id", str(100 + len(slide.shapes._spTree)))
            if text:
                para = el.txBody.find(qn("a:p"))
                for child in list(para):
                    para.remove(child)
                para.append(parse_xml(f'<a:r {nsdecls("a")}><a:t>{text}</a:t></a:r>'))
            slide.shapes._spTree.append(el)
            return


def make_pptx(path):
    prs = Presentation()
    prs.core_properties.title = "Strategy deck (core title)"
    furniture = "Meridian Holdings — Strictly Confidential"
    slides = [
        ("ZQXCANARY-TITLE Strategy 2027", ["ZQXCANARY-BODY-01 Where we play and how we win"], "Open warmly. ZQXCANARY-BODY-02 Thank the board."),
        ("Market position", ["ZQXCANARY-BODY-03 Share is up two points", "ZQXCANARY-BODY-04 Costs are flat"], ""),
        ("Priorities", ["ZQXCANARY-BODY-05 Depot renewal", "ZQXCANARY-BODY-06 Fleet retirement"], "ZQXCANARY-BODY-07 Stress the fleet timetable."),
        ("Next steps", ["ZQXCANARY-BODY-08 Board vote in March"], ""),
    ]
    for i, (title, bullets, notes) in enumerate(slides):
        layout = prs.slide_layouts[0 if i == 0 else 1]
        s = prs.slides.add_slide(layout)
        s.shapes.title.text = title
        body = s.placeholders[1]
        body.text_frame.text = bullets[0]
        for b in bullets[1:]:
            body.text_frame.add_paragraph().text = b
        if i == 2:
            tbl = s.shapes.add_table(2, 2, Inches(1), Inches(5), Inches(6), Inches(1)).table
            for r, row in enumerate([("Item", "Year"), ("Depot", "2027")]):
                for c, v in enumerate(row):
                    tbl.cell(r, c).text = v
        tb = s.shapes.add_textbox(Inches(0.5), Inches(7), Inches(5), Inches(0.4))
        tb.text_frame.text = furniture
        for ph_type in ("SLIDE_NUMBER", "FOOTER", "DATE"):
            clone_placeholder(s, layout, ph_type, "Footer text FOOTERTEXT" if ph_type == "FOOTER" else "")
        if notes:
            s.notes_slide.notes_text_frame.text = notes
    prs.save(path)


if __name__ == "__main__":
    make_docx(OUT / "board-memo.docx")
    make_pptx(OUT / "strategy-deck.pptx")
