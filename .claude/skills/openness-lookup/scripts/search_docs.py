"""Search the TIA Portal Openness documentation for a feature.

Two sources:
  pdf  - the Openness manual PDF (page text, with the nearest section heading)
  xml  - the XML doc files that ship next to the Openness DLLs (one entry per
         public type/method/property, with its <summary>)

Usage:
  python search_docs.py move tag table
  python search_docs.py --source xml PlcTagComposition
  python search_docs.py --source pdf --all-terms "tag table" import
  python search_docs.py --page 120          # print one PDF page in full

Terms are case-insensitive substrings. Quote a phrase to search it as one term.
Results are ranked by how many distinct terms match, then by hit count.
"""
import argparse
import glob
import json
import os
import re
import sys
import xml.etree.ElementTree as ET

HERE = os.path.dirname(os.path.abspath(__file__))
CACHE_DIR = os.path.join(HERE, "..", "cache")
# Every PDF in the repo root except README.pdf. A file, folder or glob also works.
DEFAULT_PDF = os.path.join(os.path.dirname(os.path.abspath(os.path.join(HERE, "..", "..", ".."))), "*.pdf")
# V19 ships its Openness manual only as an HTML help zip (no PDF). If no PDF is in the repo root,
# the newest TIAPortalOpennessenUS.zip under the TIA install is searched instead (page = one help topic).
TARGET_VERSION = 19  # the TIA Portal version this copy of the MCP is built for
HELP_ZIP_GLOB =r"C:\Program Files\Siemens\Automation\Portal V*\Help\en-US\TIAPortalOpennessenUS.zip"
HEADING_RE = re.compile(r"^(\d+(?:\.\d+){1,5})\s+(\S.{2,90})$")
TOC_NUM_RE = re.compile(r"^\d+(?:\.\d+)+$")


def find_api_dir(override):
    if override:
        return override
    env = os.environ.get("TIA_OPENNESS_API_DIR")
    if env:
        return env
    # V21+ keeps the DLLs in ...\PublicAPI\V*\net48; V19 has them directly in ...\PublicAPI\V*.
    cands = [
        d
        for d in glob.glob(r"C:\Program Files\Siemens\Automation\Portal V*\PublicAPI\V*")
        + glob.glob(r"C:\Program Files\Siemens\Automation\Portal V*\PublicAPI\V*\net48")
        if glob.glob(os.path.join(d, "Siemens.Engineering*.dll")) and ".AddIn" not in d
    ]
    if not cands:
        return None

    def ver(p):
        m = re.search(r"PublicAPI\\V(\d+)", p)
        return int(m.group(1)) if m else 0

    # This repo targets V19: prefer it even when a newer TIA Portal is installed side by side.
    preferred = [c for c in cands if ver(c) == TARGET_VERSION]
    return max(preferred or cands, key=ver)


def load_help_zip_pages(zip_path):
    """The HTML help zip as pages: one (no, title, text) per .htm topic, in file-name order."""
    import html
    import zipfile

    pages = []
    with zipfile.ZipFile(zip_path) as z:
        for name in sorted(n for n in z.namelist() if n.lower().endswith((".htm", ".html"))):
            raw = z.read(name).decode("utf-8", errors="replace")
            raw = re.sub(r"(?is)<(script|style).*?</\1>", " ", raw)
            raw = re.sub(r"(?i)<(br|/p|/div|/tr|/li|/h\d)[^>]*>", "\n", raw)
            text = html.unescape(re.sub(r"<[^>]+>", " ", raw))
            text = "\n".join(" ".join(l.split()) for l in text.splitlines() if l.strip())
            title = text.splitlines()[0][:90] if text else name
            pages.append([len(pages) + 1, title, text])
    return pages


def find_help_zip():
    zips = glob.glob(HELP_ZIP_GLOB)
    if not zips:
        return None
    def ver(p):
        return int(re.search(r"Portal V(\d+)", p).group(1))

    preferred = [z for z in zips if ver(z) == TARGET_VERSION]
    return max(preferred or zips, key=ver)


def load_pdf_pages(pdf_path):
    """Return list of (page_no, heading, text). Cached as JSON keyed on mtime."""
    os.makedirs(CACHE_DIR, exist_ok=True)
    key = f"{os.path.basename(pdf_path)}.{int(os.path.getmtime(pdf_path))}.json"
    cache = os.path.join(CACHE_DIR, re.sub(r"[^\w.]+", "_", key))
    if os.path.exists(cache):
        with open(cache, encoding="utf-8") as f:
            return json.load(f)
    if pdf_path.lower().endswith(".zip"):
        pages = load_help_zip_pages(pdf_path)
        with open(cache, "w", encoding="utf-8") as f:
            json.dump(pages, f)
        return pages
    try:
        import pymupdf
    except ImportError:
        import fitz as pymupdf
    doc = pymupdf.open(pdf_path)
    pages, heading = [], ""
    for i, page in enumerate(doc):
        text = page.get_text()
        lines = [l.strip() for l in text.splitlines()]
        # TOC pages print the section number and title on separate lines
        # ("1.11.4.1" / "Starting the 'PLC Tags' editor"); body pages print a
        # heading as one line ("1.2.9 TIA Portal Openness firewall").
        bare = [k for k, l in enumerate(lines) if TOC_NUM_RE.match(l)]
        if len(bare) >= 10:
            toc = [f"{lines[k]} {lines[k + 1]}" for k in bare if k + 1 < len(lines)]
            pages.append([i + 1, "TOC", "\n".join(toc)])
            continue
        # Label = section in effect at the top of the page, plus any sections
        # that start on it ("1.2.23 Setting attributes ... | then 1.2.24 ...").
        top, new = heading, []
        for l in lines:
            m = HEADING_RE.match(l)
            if m:
                new.append(f"{m.group(1)} {m.group(2)}")
        if new:
            heading = new[-1]
        label = top or (new[0] if new else "")
        later = [h for h in new if h != label]
        if later:
            label = f"{label} | then {', '.join(later)}" if label else ", ".join(later)
        pages.append([i + 1, label, text])
    with open(cache, "w", encoding="utf-8") as f:
        json.dump(pages, f)
    return pages


def snippets(text, terms, width=110, limit=3):
    out, low = [], text.lower()
    for t in terms:
        start = 0
        while len(out) < limit:
            i = low.find(t, start)
            if i < 0:
                break
            a, b = max(0, i - width // 2), min(len(text), i + len(t) + width // 2)
            out.append("..." + " ".join(text[a:b].split()) + "...")
            start = i + len(t) + width
    return out


WORD = False  # set by --word


def count(text, low, t):
    """Occurrences of t in text. With --word, a hit must start a word or a
    CamelCase part: 'move' matches 'Move', 'MoveTo', 'TagMove', 'move it',
    but not 'Remove'."""
    if not WORD:
        return low.count(t)
    n, i = 0, low.find(t)
    while i >= 0:
        if i == 0 or not text[i - 1].isalpha() or text[i].isupper():
            n += 1
        i = low.find(t, i + 1)
    return n


def score(text, terms):
    low = text.lower()
    counts = [count(text, low, t) for t in terms]
    return sum(1 for c in counts if c), sum(counts)


def pdf_files(spec):
    """spec may be a file, a folder, or a glob. Returns existing PDF paths."""
    if os.path.isdir(spec):
        spec = os.path.join(spec, "*.pdf")
    paths = glob.glob(spec) if any(c in spec for c in "*?[") else [spec]
    return [p for p in paths if os.path.isfile(p) and "readme" not in os.path.basename(p).lower()]


def search_pdf(paths, terms, all_terms, limit):
    # (file, page_no, heading, text) for every page of every PDF
    pages = []
    for p in paths:
        for no, heading, text in load_pdf_pages(p):
            pages.append((os.path.basename(p), no, heading, text))
    body = [pg for pg in pages if pg[2] != "TOC"]

    # Section numbers that actually have body text in one of the PDFs.
    present = set()
    for _, _, _, text in body:
        for line in text.splitlines():
            m = HEADING_RE.match(line.strip())
            if m:
                present.add(m.group(1))

    sections, seen = [], set()
    for _, _, heading, text in pages:
        if heading != "TOC":
            continue
        for line in text.splitlines():
            if line in seen:
                continue
            d, _ = score(line, terms)
            if d and (not all_terms or d == len(terms)):
                seen.add(line)
                sections.append((d, line))
    sections.sort(key=lambda s: -s[0])
    print(f"## PDF table of contents: {len(sections)} matching sections")
    print("   ('NOT IN PDF' = listed in the TOC but its pages are not in the loaded PDFs)")
    for _, line in sections[:limit]:
        num = line.split(" ", 1)[0]
        flag = "" if num in present else "   <-- NOT IN PDF"
        print(f"    {line}{flag}")
    print()

    hits = []
    for fname, no, heading, text in body:
        distinct, total = score(text, terms)
        if distinct == 0 or (all_terms and distinct < len(terms)):
            continue
        hits.append((distinct, total, fname, no, heading, text))
    hits.sort(key=lambda h: (-h[0], -h[1], h[2], h[3]))
    print(f"## PDF body: {len(hits)} matching pages (showing {min(limit, len(hits))})")
    for distinct, total, fname, no, heading, text in hits[:limit]:
        where = f"p.{no}" if len(paths) == 1 else f"{fname} p.{no}"
        print(f"\n[{where}] {heading}  (terms {distinct}/{len(terms)}, hits {total})")
        for s in snippets(text, terms):
            print("   ", s)


def load_xml_members(api_dir):
    members = []
    for path in sorted(glob.glob(os.path.join(api_dir, "*.xml"))):
        asm = os.path.splitext(os.path.basename(path))[0]
        try:
            root = ET.parse(path).getroot()
        except ET.ParseError:
            continue
        for m in root.iter("member"):
            name = m.get("name", "")
            if "#" in name:  # explicit interface impls, pure noise
                continue
            if re.search(r"\.(Equals|GetHashCode|ToString|GetEnumerator)(\(|$)", name):
                continue
            summ = " ".join("".join(m.find("summary").itertext()).split()) if m.find("summary") is not None else ""
            members.append((asm, name, summ))
    return members


def search_xml(api_dir, terms, all_terms, limit, names_only):
    members = load_xml_members(api_dir)
    hits = []
    for asm, name, summ in members:
        hay = name if names_only else f"{name} {summ}"
        distinct, total = score(hay, terms)
        if distinct == 0 or (all_terms and distinct < len(terms)):
            continue
        low = name.lower()
        name_bonus = sum(1 for t in terms if t in low)
        # A term that is exactly the declaring type (".PlcTag.Export") outranks
        # one that is only a prefix of it (".PlcTagProvider.").
        name_bonus += sum(2 for t in terms if re.search(r"[.:]" + re.escape(t) + r"(\.|$)", low))
        hits.append((distinct, name_bonus, total, asm, name, summ))
    hits.sort(key=lambda h: (-h[0], -h[1], -h[2], h[4]))
    print(f"## XML API docs ({api_dir}): {len(hits)} matching members (showing {min(limit, len(hits))})")
    print("   kinds: T=type M=method P=property F=field/enum value E=event")
    for _, _, _, asm, name, summ in hits[:limit]:
        print(f"\n{name}   [{asm}]")
        if summ:
            print("    " + (summ[:300] + ("..." if len(summ) > 300 else "")))


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("terms", nargs="*")
    ap.add_argument("--source", choices=["all", "pdf", "xml"], default="all")
    ap.add_argument("--all-terms", action="store_true", help="only show results containing every term")
    ap.add_argument("--names-only", action="store_true", help="xml: match member names only, not summaries")
    ap.add_argument("--word", action="store_true", help="match at word/CamelCase starts only ('move' won't hit 'Remove')")
    ap.add_argument("--limit", type=int, default=15)
    ap.add_argument("--pdf", default=os.environ.get("TIA_OPENNESS_PDF", DEFAULT_PDF))
    ap.add_argument("--api-dir", default=None)
    ap.add_argument("--page", type=int, help="print one PDF page in full and exit")
    a = ap.parse_args()

    sys.stdout.reconfigure(encoding="utf-8", errors="replace")
    global WORD
    WORD = a.word

    paths = pdf_files(a.pdf)
    if not paths and a.pdf == DEFAULT_PDF:
        z = find_help_zip()
        paths = [z] if z else []
    if a.page:
        if len(paths) != 1:
            ap.error("--page needs exactly one PDF; pass it with --pdf")
        pages = load_pdf_pages(paths[0])
        no, heading, text = pages[a.page - 1]
        print(f"[p.{no}] {heading}\n{text}")
        return
    if not a.terms:
        ap.error("give at least one search term")
    terms = [t.lower() for t in a.terms]

    if a.source in ("all", "pdf"):
        if paths:
            search_pdf(paths, terms, a.all_terms, a.limit)
        else:
            print(f"## No PDF found at {a.pdf} (set TIA_OPENNESS_PDF or --pdf)")
        print()
    if a.source in ("all", "xml"):
        api_dir = find_api_dir(a.api_dir)
        if api_dir and os.path.isdir(api_dir):
            search_xml(api_dir, terms, a.all_terms, a.limit, a.names_only)
        else:
            print("## Openness API folder not found (set TIA_OPENNESS_API_DIR or --api-dir)")


if __name__ == "__main__":
    main()
