#!/usr/bin/env python3
"""Generates board-memo.pdf and scan-only.pdf, the PDF fixtures for `parse-document`.

Needs reportlab (pip3 install --target <scratch> reportlab, then PYTHONPATH=<scratch>).
Run: python3 make_pdf.py [output directory]

board-memo.pdf is a four-page memo laid out line by line, so the things a reader must
undo are placed on purpose:
  - a running header "Meridian Holdings — Board Memorandum" and a footer
    "Privileged & Confidential" + "Page N of 4" on every page (furniture: must NOT
    reach the output);
  - a To/From/Date/Re block set as two columns (must read as rows);
  - a sentence that runs over the page 1 -> 2 break ("... the northern depot" / "and the
    two ageing vessels ..."), which must come out as one paragraph;
  - "infra-" at a line end with "structure" on the next (must read "infrastructure"),
    while "long-term" keeps its own hyphen;
  - a footnote at the foot of page 2 with a raised mark in the text (the mark goes, the
    note follows its paragraph);
  - a two-column page (page 3) whose left column must be read before its right.
Canaries: ZQXCANARY-TITLE in the title, ZQXCANARY-BODY-NN in body paragraphs.

scan-only.pdf is one page holding a picture and no text: the reader must say NoText.
"""
import sys
from pathlib import Path

from reportlab.lib.pagesizes import letter
from reportlab.pdfbase.pdfmetrics import stringWidth
from reportlab.pdfgen import canvas

OUT = Path(sys.argv[1]) if len(sys.argv) > 1 else Path(__file__).parent
W, H = letter
LEFT, RIGHT = 72, W - 72
BODY, LEAD = 11, 15
PAGES = 4


def wrap(text, width, font="Helvetica", size=BODY):
    """Greedy wrap; a '|' in the text forces a line break at that point."""
    lines = []
    for forced in text.split("|"):
        line = ""
        for word in forced.split():
            trial = (line + " " + word).strip()
            if stringWidth(trial, font, size) <= width:
                line = trial
            else:
                lines.append(line)
                line = word
        lines.append(line)
    return lines


class Memo:
    def __init__(self, path):
        self.c = canvas.Canvas(str(path), pagesize=letter)
        self.c.setTitle("Microsoft Word - memo_v7_FINAL.docx")  # a junk title, as Word writes
        self.page = 1
        self.y = H - 110
        self.furniture()

    def furniture(self):
        c = self.c
        c.setFont("Helvetica", 9)
        c.drawString(LEFT, H - 48, "Meridian Holdings — Board Memorandum")
        c.line(LEFT, H - 54, RIGHT, H - 54)
        c.drawString(LEFT, 40, "Privileged & Confidential")
        c.drawRightString(RIGHT, 40, f"Page {self.page} of {PAGES}")

    def new_page(self):
        self.c.showPage()
        self.page += 1
        self.y = H - 90
        self.furniture()

    def heading(self, text):
        self.y -= 8
        self.c.setFont("Helvetica-Bold", 13)
        self.c.drawString(LEFT, self.y, text)
        self.y -= LEAD + 6

    def para(self, text, x=LEFT, width=None, mark_after=None):
        """Draws a paragraph; mark_after=(word, mark) raises a footnote mark after that word."""
        width = width or (RIGHT - x)
        for line in wrap(text, width):
            self.c.setFont("Helvetica", BODY)
            self.c.drawString(x, self.y, line)
            if mark_after and mark_after[0] in line:
                at = x + stringWidth(line[: line.index(mark_after[0]) + len(mark_after[0])], "Helvetica", BODY)
                self.c.setFont("Helvetica", 7)
                self.c.drawString(at + 0.5, self.y + 4, mark_after[1])
            self.y -= LEAD
        self.y -= 8

    def lines(self, lines, x=LEFT):
        self.c.setFont("Helvetica", BODY)
        for line in lines:
            self.c.drawString(x, self.y, line)
            self.y -= LEAD


def board_memo(path):
    m = Memo(path)
    c = m.c

    c.setFont("Helvetica-Bold", 20)
    c.drawString(LEFT, m.y, "ZQXCANARY-TITLE Annual Capital Plan")
    m.y -= 34

    # Label / value block: two columns on shared baselines.
    c.setFont("Helvetica", BODY)
    for label, value in (("To:", "The Board of Directors"), ("From:", "Chief Financial Officer"),
                         ("Date:", "3 November 2026"), ("Re:", "Capital plan for approval")):
        c.drawString(LEFT, m.y, label)
        c.drawString(LEFT + 150, m.y, value)
        m.y -= LEAD
    m.y -= 14

    m.heading("Summary")
    m.para("ZQXCANARY-BODY-01 The board is asked to approve the capital plan for the coming year. "
           "The plan renews the estate over a long-term horizon and pays for itself within the period, "
           "on the assumptions set out below and tested by the audit committee in October.")
    m.para("ZQXCANARY-BODY-02 Spending rises by four percent, nearly all of it to renew infra-|"
           "structure that has reached the end of its working life, and none of it is discretionary.")
    m.heading("What the plan pays for")
    m.para("ZQXCANARY-BODY-03 Three items account for nine tenths of the total. Each has been costed by an "
           "outside surveyor and each carries a contingency of ten percent, which experience on the last "
           "two programmes suggests is enough.")
    # Fill the page so the next paragraph is cut by the page break, mid-sentence.
    m.para("ZQXCANARY-BODY-04 The committee looked at leasing instead of buying and found it dearer in "
           "every year after the third. It also looked at deferring the work, which saves money this year "
           "and costs more than it saves in each of the four years that follow, because the repairs that "
           "keep the present estate running grow faster than the price of replacing it.")
    m.para("ZQXCANARY-BODY-05 Deferral would also leave the group exposed to a failure at the depot during "
           "the winter peak, when there is no spare capacity anywhere in the network and a week's closure "
           "would cost more than the whole of the first year's programme.")
    first_half = ("ZQXCANARY-BODY-06 The largest single commitment is the replacement of the northern depot")
    for line in wrap(first_half, RIGHT - LEFT):
        c.setFont("Helvetica", BODY)
        c.drawString(LEFT, m.y, line)
        m.y -= LEAD

    m.new_page()
    m.para("and the two ageing vessels that serve it, which together take sixty percent of the budget and "
           "cannot sensibly be separated, since the new depot is built for the larger ships.",
           mark_after=("budget", "1"))
    m.para("ZQXCANARY-BODY-07 The pension buy-in is the third item. It removes a liability that has moved "
           "the group's results in four of the last six years.")
    m.heading("Risks")
    m.para("ZQXCANARY-BODY-08 The main risk is the price of steel. A rise of a fifth would add two million "
           "to the vessels and would be met from contingency.")
    # Footnote at the foot of the page, smaller type, under a short rule.
    c.line(LEFT, 96, LEFT + 120, 96)
    c.setFont("Helvetica", 7)
    c.drawString(LEFT, 84, "1")
    c.setFont("Helvetica", 9)
    c.drawString(LEFT + 6, 82, "ZQXCANARY-BODY-09 Budget figures are in nominal pounds and exclude financing costs.")

    m.new_page()
    m.heading("Timetable and decision")
    col = (RIGHT - LEFT - 24) / 2
    top = m.y
    m.para("ZQXCANARY-BODY-10 LEFTCOLUMN The depot contract is let in March. Work starts on site in June "
           "and the first berth opens the following spring, eight weeks before the peak.", width=col)
    m.para("ZQXCANARY-BODY-11 LEFTCOLUMN The first vessel is delivered a year later and the second six "
           "months after that.", width=col)
    m.y = top
    m.para("ZQXCANARY-BODY-12 RIGHTCOLUMN The board is asked to approve the plan in full. Approval in part "
           "would delay the depot by a year.", x=LEFT + col + 24, width=col)
    m.para("ZQXCANARY-BODY-13 RIGHTCOLUMN The committee recommends approval.", x=LEFT + col + 24, width=col)

    m.new_page()
    m.heading("Appendix")
    m.para("ZQXCANARY-BODY-14 Supporting schedules are held by the company secretary and are available "
           "to any director on request.")
    c.save()


def scan_only(path):
    c = canvas.Canvas(str(path), pagesize=letter)
    c.setFillGray(0.85)
    c.rect(72, 72, W - 144, H - 144, stroke=0, fill=1)  # a picture of a page: no text at all
    for i in range(30):
        c.setFillGray(0.4)
        c.rect(100, H - 140 - i * 18, W - 200 - (i % 4) * 40, 6, stroke=0, fill=1)
    c.save()


board_memo(OUT / "board-memo.pdf")
scan_only(OUT / "scan-only.pdf")
print("wrote", OUT / "board-memo.pdf", OUT / "scan-only.pdf")
