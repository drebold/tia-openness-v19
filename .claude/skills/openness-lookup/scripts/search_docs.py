"""Search the TIA Portal Openness documentation for a feature.

Two sources:
  pdf  - the Openness manual PDF (page text, with the nearest section heading)
  xml  - the XML doc files that ship next to the Openness DLLs (one entry per
         public type/method/property, with its <summary>)

Usage:
  python search_docs.py move tag table
  python search_docs.py --source xml PlcTagComposition
  python search_docs.py --source pdf --all-terms "tag table" import
  python search_docs.py --toc "tag table"   # matching section titles and pages (no body text)
  python search_docs.py --section 4.2.4     # print one whole section
  python search_docs.py --page 120          # print one PDF page in full

Terms are case-insensitive substrings. Quote a phrase to search it as one term.
Results are ranked by how many distinct terms match, then by hit count.
"""
import argparse
import bisect
import glob
import hashlib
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


def page_text(page):
    """Page text with each numbered heading on one line. Some manuals print the number
    and the title as two separate bold lines, which HEADING_RE can't see."""
    text = page.get_text()
    bold = []  # (size, top, text) of heading-sized bold lines
    for block in page.get_text("dict")["blocks"]:
        for line in block.get("lines", []):
            spans = [x for x in line["spans"] if x["text"].strip()]
            if spans and "Bold" in spans[0]["font"] and spans[0]["size"] > 10.5:
                bold.append((spans[0]["size"], line["bbox"][1], "".join(x["text"] for x in line["spans"]).strip()))
    for i, (size, top, num) in enumerate(bold[:-1]):
        if not (TOC_NUM_RE.match(num) and abs(bold[i + 1][1] - top) < 3):
            continue
        parts, y = [bold[i + 1][2]], bold[i + 1][1]
        for size2, top2, more in bold[i + 2:]:  # a title wrapped onto further lines
            if size2 != size or not 0 < top2 - y <= 16 or TOC_NUM_RE.match(more):
                break
            parts.append(more)
            y = top2
        pattern = r"\s+".join(re.escape(t) for t in [num] + " ".join(parts).split())
        joined = f"{num} {' '.join(' '.join(parts).split())}"
        text = re.sub(pattern, lambda _: joined, text, count=1)
    return text


def cache_path(doc_path, suffix):
    """Keyed on the file's content, not its mtime, so a committed cache still hits after a clone."""
    with open(doc_path, "rb") as f:
        digest = hashlib.sha1(f.read()).hexdigest()[:12]
    return os.path.join(CACHE_DIR, re.sub(r"[^\w.]+", "_", f"{os.path.basename(doc_path)}.{digest}{suffix}"))


def load_pdf_pages(pdf_path):
    """Return list of (page_no, heading, text). Cached as JSON keyed on the file's content."""
    os.makedirs(CACHE_DIR, exist_ok=True)
    cache = cache_path(pdf_path, ".json")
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
        text = page_text(page)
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


def in_chapter_order(heads):
    """Drop numbers from running text that look like headings: keep the longest run of
    entries whose chapter number never goes down."""
    tails, ends, prev = [], [], []  # patience sorting: best chapter / entry per run length
    for i, (_, title, _) in enumerate(heads):
        chapter = int(title.split(".", 1)[0])
        k = bisect.bisect_right(tails, chapter)
        prev.append(ends[k - 1] if k else None)
        if k == len(tails):
            tails.append(chapter)
            ends.append(i)
        else:
            tails[k], ends[k] = chapter, i
    keep, i = [], ends[-1] if ends else None
    while i is not None:
        keep.append(heads[i])
        i = prev[i]
    return keep[::-1]


def load_index(pdf_path):
    """Section index: [level, title, page] in document order. Built from the PDF's
    bookmarks, else from numbered headings; cached next to the page text."""
    pages = load_pdf_pages(pdf_path)
    cache = cache_path(pdf_path, ".toc.json")
    if os.path.exists(cache):
        with open(cache, encoding="utf-8") as f:
            return json.load(f)
    index = []
    if pdf_path.lower().endswith(".zip"):
        index = [[1, title, no] for no, title, _ in pages]
    else:
        try:
            import pymupdf
        except ImportError:
            import fitz as pymupdf
        with pymupdf.open(pdf_path) as doc:
            marks = [[lvl, " ".join(title.split()), max(page, 1)] for lvl, title, page in doc.get_toc()]
        # Some PDFs bookmark every page with its chapter title: keep only the first of each.
        seen = set()
        marks = [m for m in marks if not (m[1] in seen or seen.add(m[1]))]
        heads, seen = [], set()
        for no, heading, text in pages:
            if heading == "TOC":
                continue
            for line in text.splitlines():
                m = HEADING_RE.match(line.strip())
                title = f"{m.group(1)} {m.group(2)}" if m else None
                if title and m.group(1) not in seen:  # first heading per number
                    seen.add(m.group(1))
                    heads.append([m.group(1).count("."), title, no])
        heads = in_chapter_order(heads)
        # Whichever is more detailed wins.
        index = heads if len(heads) > len(marks) else marks
    with open(cache, "w", encoding="utf-8") as f:
        json.dump(index, f)
    return index


def section_end(index, i):
    """(last page, next entry or None): a section runs to the next heading at its level or above."""
    for entry in index[i + 1:]:
        if entry[0] <= index[i][0]:
            return max(entry[2], index[i][2]), entry
    return None, None


def index_line(path, index, i, multi):
    _, title, first = index[i]
    last, _ = section_end(index, i)
    span = f"p.{first}" if last == first else f"p.{first}-{last or 'end'}"
    return f"{os.path.basename(path) + ' ' if multi else ''}{span:<12} {title}"


def index_matches(paths, terms, all_terms):
    out = []
    for p in paths:
        index = load_index(p)
        for i, (_, title, _) in enumerate(index):
            d, total = score(title, terms)
            if d and (not all_terms or d == len(terms)):
                out.append((d, total, index_line(p, index, i, len(paths) > 1)))
    out.sort(key=lambda m: (-m[0], -m[1]))
    return [m[2] for m in out]


def heading_offset(text, title):
    """Where the heading's own line starts in a page's text, or None."""
    num = title.split(" ", 1)[0]
    want = " ".join(title.split()).lower()
    pos = 0
    for line in text.splitlines(keepends=True):
        clean = " ".join(line.split()).lower()
        if clean and (clean == want or (TOC_NUM_RE.match(num) and (clean == num or clean.startswith(num + " ")))):
            return pos
        pos += len(line)
    return None


def print_section(paths, wanted, max_chars):
    """wanted is a section number ('4.2.4') or part of a title. Returns an exit code."""
    low = wanted.lower()
    exact, partial = [], []
    for p in paths:
        index = load_index(p)
        for i, (_, title, _) in enumerate(index):
            t = title.lower()
            if t == low or t.startswith(low + " "):
                exact.append((p, index, i))
            elif low in t:
                partial.append((p, index, i))
    found = exact or partial
    if len(found) != 1:
        print(f"{len(found)} sections match '{wanted}'" + (":" if found else "; try --toc <term>"))
        for p, index, i in found[:30]:
            print("   ", index_line(p, index, i, len(paths) > 1))
        return 1
    path, index, i = found[0]
    pages = load_pdf_pages(path)
    _, title, first = index[i]
    last, nxt = section_end(index, i)
    last = last or len(pages)
    parts = []
    for no in range(first, last + 1):
        text = pages[no - 1][2]
        start, end = 0, len(text)
        if no == first:
            start = heading_offset(text, title) or 0
        if nxt and no == nxt[2]:
            cut = heading_offset(text[start:], nxt[1])
            if cut is not None:
                end = start + cut
        if text[start:end].strip():
            parts.append(f"--- p.{no} ---\n{text[start:end].rstrip()}")
    body = "\n".join(parts)
    print(f"[{index_line(path, index, i, len(paths) > 1)}]")
    print(body[:max_chars])
    if len(body) > max_chars:
        print(f"\n... cut at {max_chars} of {len(body)} characters. Open a subsection, use --page, or raise --max-chars.")
    return 0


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

    sections = index_matches(paths, terms, all_terms)
    print(f"## PDF section index: {len(sections)} matching titles (showing {min(limit, len(sections))}); read one with --section")
    for line in sections[:limit]:
        print("   ", line)
    print()

    hits = []
    for fname, no, heading, text in body:
        distinct, total = score(text, terms)
        if distinct == 0 or (all_terms and distinct < len(terms)):
            continue
        hits.append((distinct, total, fname, no, heading, text))
    # Pages whose section title carries a term come first among equal matches.
    hits.sort(key=lambda h: (-h[0], -score(h[4], terms)[0], -h[1], h[2], h[3]))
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
    ap.add_argument("--toc", action="store_true", help="only list section titles matching the terms (no terms: the x.y overview)")
    ap.add_argument("--section", help="print one section, by number or part of its title, and exit")
    ap.add_argument("--max-chars", type=int, default=20000, help="cap for --section output")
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
        if a.source in ("all", "pdf"):
            print("NOTE: the V19 Openness manual PDF is not in the repo root. "
                  + ("Using the TIA help zip instead, which may be less complete and has no section numbers." if z
                     else "No TIA help zip was found either.")
                  + " Tell the user; see SKILL.md.\n")
    if a.page:
        if len(paths) != 1:
            ap.error("--page needs exactly one PDF; pass it with --pdf")
        pages = load_pdf_pages(paths[0])
        no, heading, text = pages[a.page - 1]
        print(f"[p.{no}] {heading}\n{text}")
        return
    if a.section:
        if not paths:
            ap.error("no PDF found")
        sys.exit(print_section(paths, a.section, a.max_chars))
    if a.toc:
        if not paths:
            ap.error("no PDF found")
        if a.terms:
            lines = index_matches(paths, [t.lower() for t in a.terms], a.all_terms)
            limit = max(a.limit, 40)
        else:
            lines, limit = [], None
            for p in paths:
                index = load_index(p)
                lines += [index_line(p, index, i, len(paths) > 1) for i, e in enumerate(index) if e[0] <= 1]
        print(f"## {len(lines)} sections")
        for line in lines[:limit]:
            print("   ", line)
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
