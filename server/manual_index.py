"""Section-level search of the official T-FLEX CAD 18 manual."""
from __future__ import annotations

import argparse
from concurrent.futures import ThreadPoolExecutor
from contextlib import closing
from html.parser import HTMLParser
import os
from pathlib import Path
import re
import sqlite3
from urllib.error import URLError
from urllib.parse import urljoin, urlsplit
from urllib.request import urlopen

from api_index import ROOT


VERSION = "18"
BASE = "https://www.tflexcad.ru/help/cad/18/"
CONTENTS = BASE + "hmcontent.htm"
OMIT = {"script", "style", "nav", "footer", "head"}
BLOCK = {"article", "div", "p", "li", "ul", "ol", "table", "tr", "td", "br", "section"}


class ManualPage(HTMLParser):
    def __init__(self, html: str):
        super().__init__(convert_charrefs=True)
        self.links: list[str] = []
        self.sections: list[tuple[str, str, str]] = []
        self.title = ""
        self.heading = ""
        self.anchor = ""
        self.pending_anchor = ""
        self.body: list[str] = []
        self.heading_text: list[str] | None = None
        self.skipped: list[str] = []
        self.in_title = False
        self.feed(html)
        self.close()
        self.flush()

    def flush(self):
        text = " ".join("".join(self.body).split())
        if text:
            self.sections.append((self.heading or self.title, self.anchor, text))
        self.body.clear()

    def handle_starttag(self, tag, attrs):
        attrs = dict(attrs)
        if tag == "a" and attrs.get("href"):
            self.links.append(attrs["href"])
        if tag == "title":
            self.in_title = True
        if tag in OMIT:
            self.skipped.append(tag)
        if self.skipped:
            return
        if re.fullmatch(r"h[1-6]", tag):
            self.flush()
            self.heading_text = []
            self.anchor = attrs.get("id") or self.pending_anchor
        if tag == "a" and (anchor := attrs.get("id") or attrs.get("name")):
            if self.heading_text is not None:
                self.anchor = anchor
            else:
                self.pending_anchor = anchor
        if tag in BLOCK:
            self.body.append(" ")

    def handle_endtag(self, tag):
        if tag == "title":
            self.in_title = False
        if self.skipped:
            if tag == self.skipped[-1]:
                self.skipped.pop()
            return
        if self.heading_text is not None and re.fullmatch(r"h[1-6]", tag):
            self.heading = " ".join("".join(self.heading_text).split())
            self.heading_text = None
            self.pending_anchor = ""
        elif tag in BLOCK:
            self.body.append(" ")

    def handle_data(self, data):
        if self.in_title:
            self.title += data
        if not self.skipped:
            (self.body if self.heading_text is None else self.heading_text).append(data)


def decode_html(data: bytes, charset: str | None = None) -> str:
    if charset is None:
        match = re.search(rb"""charset\s*=\s*['"]?([\w-]+)""", data[:8192], re.I)
        charset = match[1].decode("ascii") if match else None
    for encoding in filter(None, ("utf-8-sig" if data.startswith(b"\xef\xbb\xbf") else None, charset, "utf-8")):
        try:
            return data.decode(encoding)
        except (UnicodeDecodeError, LookupError):
            continue
    return data.decode("cp1251", errors="replace")


def official_topics(toc: ManualPage) -> list[str]:
    topics = {}
    for href in toc.links:
        target = urlsplit(urljoin(CONTENTS, href))
        if (target.scheme == "https" and target.netloc in {"www.tflexcad.ru", "tflexcad.ru"}
                and re.fullmatch(r"/help/cad/18/[\w.-]+\.html?", target.path, re.I)):
            name = target.path.rsplit("/", 1)[1]
            if not name.startswith("hm") and name != "index.html":
                topics[BASE + name] = None
    return list(topics)


def fetch(url: str) -> ManualPage:
    with urlopen(url, timeout=15) as response:
        location = urlsplit(response.geturl())
        if location.netloc not in {"www.tflexcad.ru", "tflexcad.ru"} or not location.path.startswith("/help/cad/18/"):
            raise ValueError(f"T-FLEX redirected away from the version 18 manual: {url}")
        return ManualPage(decode_html(response.read(4 * 1024 * 1024), response.headers.get_content_charset()))


def sections(page: ManualPage, source: str):
    for title, anchor, body in page.sections:
        if title or page.title:
            yield title or page.title, body, source + ("#" + anchor if anchor else ""), VERSION


def download_topic(url: str):
    for attempt in range(2):
        try:
            return list(sections(fetch(url), url)), None
        except OSError as exc:
            if attempt:
                return [], str(exc)
        except ValueError as exc:
            return [], str(exc)


class ManualIndex:
    def __init__(self, db: Path | None = None):
        self.db = db or Path(os.environ.get("TFLEX_MANUAL_INDEX", ROOT / ".tflex-mcp" / "manual.sqlite3"))

    def rebuild(self, local: Path | None = None) -> dict:
        failures = []
        rows = []
        if local is not None:
            files = sorted(path for path in local.rglob("*")
                           if path.suffix.lower() in {".htm", ".html"} and not path.name.startswith("hm"))
            for path in files:
                rows.extend(sections(ManualPage(decode_html(path.read_bytes())), str(path.resolve())))
        else:
            files = official_topics(fetch(CONTENTS))
            with ThreadPoolExecutor(max_workers=8) as pool:
                for url, (items, error) in zip(files, pool.map(download_topic, files)):
                    if error or not items:
                        failures.append({"source": url, "error": error or "No text sections found"})
                    rows.extend(items)
        if not rows:
            raise ValueError("No version 18 manual sections were found. The existing index was preserved.")
        self.db.parent.mkdir(parents=True, exist_ok=True)
        with closing(sqlite3.connect(self.db, timeout=30)) as conn, conn:
            conn.execute("BEGIN IMMEDIATE")
            conn.execute("DROP TABLE IF EXISTS manual_fts")
            conn.execute("""CREATE VIRTUAL TABLE manual_fts USING fts5(
                title, body, source UNINDEXED, version UNINDEXED,
                tokenize='unicode61 remove_diacritics 2')""")
            conn.executemany("INSERT INTO manual_fts VALUES (?,?,?,?)", rows)
        return {"index": str(self.db), "topics": len(files), "sections": len(rows), "failed": failures}

    def search(self, query: str, limit: int = 5) -> dict:
        if not self.db.is_file():
            raise ValueError("Build the manual index with: python server/manual_index.py [--local DIRECTORY]")
        tokens = list(dict.fromkeys(re.findall(r"[^\W_]+", query.casefold())[:16]))
        if not tokens:
            return {"results": []}
        with closing(sqlite3.connect(self.db.resolve().as_uri() + "?mode=ro", uri=True, timeout=30)) as conn:
            conn.row_factory = sqlite3.Row
            # The Russian manual uses inflected forms. Prefix queries cover common
            # endings while still requiring all concepts before falling back.
            terms = [f'"{token[:-2]}"*' if re.fullmatch(r"[а-яё]{7,}", token) else f'"{token}"'
                     for token in tokens]
            hits = []
            for join in (" AND ", " OR "):
                match = join.join(terms)
                hits = conn.execute("""SELECT title, source, version,
                        snippet(manual_fts, 1, '', '', ' … ', 24) AS fragment
                    FROM manual_fts WHERE manual_fts MATCH ?
                    ORDER BY bm25(manual_fts, 6, 1), rowid LIMIT ?""", (match, limit)).fetchall()
                if hits:
                    break
        return {"results": [dict(row) for row in hits]}


if __name__ == "__main__":
    import json

    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--local", type=Path, help="Local copy of the official version 18 HTML help")
    parser.add_argument("--db", type=Path)
    options = parser.parse_args()
    try:
        print(json.dumps(ManualIndex(options.db).rebuild(options.local), ensure_ascii=False))
    except (URLError, ValueError) as exc:
        parser.exit(1, f"{exc}\n")
