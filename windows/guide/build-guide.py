"""Builds Amanu-Setup-Guide.html and .docx from setup-guide.src.html and the pictures in img/.

    python build-guide.py

The clear-pages assembler inlines the page's theme; this script then puts each
picture into the page as a data URI, so the guide stays one file that can be
mailed, and into the Word copy, whose converter leaves only "[image: …]" behind.
The pictures are screenshots of a test copy of Amanu started with AMANU_TEST_DATA
(a Debug build), so they show the defaults and none of the owner's recordings.
"""
import base64, glob, os, re, subprocess, sys
from pathlib import Path

HERE = Path(__file__).resolve().parent
SOURCE, PAGE, WORD = HERE / 'setup-guide.src.html', HERE / 'Amanu-Setup-Guide.html', HERE / 'Amanu-Setup-Guide.docx'
CONVERTER = Path.home() / '.claude/skills/html-to-docx/html_to_docx.py'


def assembler() -> Path:
    found = [Path(p) for p in glob.glob(str(Path.home() / '.claude/skills/**/clear-pages/scripts/assemble.py'), recursive=True)
             if '.trash' not in p and '.staging' not in p]
    if not found:
        sys.exit('The clear-pages skill (assemble.py) is not installed.')
    return found[0]


subprocess.run([sys.executable, str(assembler()), str(SOURCE), '-o', str(PAGE)], check=True)

# The Word copy is made from the page with relative picture paths, then the pictures go in.
subprocess.run([sys.executable, str(CONVERTER), str(PAGE), '-o', str(WORD)], check=True)
from docx import Document
from docx.shared import Cm
pictures = dict(re.findall(r'<img src="(img/[^"]+)" alt="([^"]*)"', SOURCE.read_text(encoding='utf-8')))
by_alt = {alt: HERE / src for src, alt in pictures.items()}
document = Document(str(WORD))
placed = 0
for paragraph in document.paragraphs:
    match = re.fullmatch(r'\s*\[image: (.+)\]\s*', paragraph.text)
    if match and match.group(1) in by_alt:
        for run in paragraph.runs:
            run.text = ''
        paragraph.runs[0].add_picture(str(by_alt[match.group(1)]), width=Cm(16))
        placed += 1
document.save(str(WORD))

page = PAGE.read_text(encoding='utf-8')
def inline(match):
    data = base64.b64encode((HERE / match.group(1)).read_bytes()).decode('ascii')
    return f'<img src="data:image/png;base64,{data}"'
page, count = re.subn(r'<img src="(img/[^"]+\.png)"', inline, page)
PAGE.write_text(page, encoding='utf-8', newline='\n')
print(f'{PAGE.name}: {count} pictures inlined, {PAGE.stat().st_size // 1024} KB; {WORD.name}: {placed} pictures placed')
