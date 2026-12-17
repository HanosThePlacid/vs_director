#!/usr/bin/env python3
"""Convert MODDB.md (simple Markdown) to HTML for the ModDB description editor.

Supports: # headings, paragraphs, - / * bullet lists (one level), **bold**, *italic*,
`code`, [text](url), --- rules. Usage: moddb_md2html.py MODDB.md > out.html
"""
import html
import re
import sys


def inline(text: str) -> str:
    text = html.escape(text, quote=False)
    text = re.sub(r"`([^`]+)`", r"<code>\1</code>", text)
    text = re.sub(r"\*\*([^*]+)\*\*", r"<strong>\1</strong>", text)
    text = re.sub(r"(?<![*\w])\*([^*\s][^*]*)\*(?!\w)", r"<em>\1</em>", text)
    text = re.sub(r"\[([^\]]+)\]\(([^)\s]+)\)", r'<a href="\2">\1</a>', text)
    return text


def convert(source: str) -> str:
    out, para, items, rows = [], [], [], []

    def flush():
        if para:
            out.append("<p>" + inline(" ".join(para)) + "</p>")
            para.clear()
        if items:
            out.append("<ul>" + "".join("<li>" + inline(i) + "</li>" for i in items) + "</ul>")
            items.clear()
        if rows:
            head, body = rows[0], [r for r in rows[1:] if not all(re.match(r"^:?-+:?$", c) for c in r)]
            out.append("<table><thead><tr>" + "".join("<th>" + inline(c) + "</th>" for c in head) + "</tr></thead><tbody>"
                       + "".join("<tr>" + "".join("<td>" + inline(c) + "</td>" for c in r) + "</tr>" for r in body)
                       + "</tbody></table>")
            rows.clear()

    for raw in source.splitlines():
        line = raw.rstrip()
        if not line.strip():
            flush()
            continue
        if line.lstrip().startswith("|"):
            if para or items:
                flush()
            rows.append([c.strip() for c in line.strip().strip("|").split("|")])
            continue
        if rows:
            flush()
        quote = re.match(r"^>\s?(.*)$", line)
        if quote:
            flush()
            out.append("<blockquote><p>" + inline(quote.group(1)) + "</p></blockquote>")
            continue
        heading = re.match(r"^(#{1,6})\s+(.*)$", line)
        if heading:
            flush()
            if len(heading.group(1)) == 1 and not out:
                continue  # page title: ModDB shows the mod name already
            level = len(heading.group(1))
            out.append(f"<h{level}>{inline(heading.group(2))}</h{level}>")
            continue
        if re.match(r"^-{3,}$", line.strip()):
            flush()
            out.append("<hr>")
            continue
        bullet = re.match(r"^\s*[-*]\s+(.*)$", line)
        if bullet:
            if para:
                out.append("<p>" + inline(" ".join(para)) + "</p>")
                para.clear()
            items.append(bullet.group(1))
            continue
        if items and raw.startswith("  "):
            items[-1] += " " + line.strip()
            continue
        if items:
            flush()
        para.append(line.strip())
    flush()
    return "\n".join(out)


if __name__ == "__main__":
    with open(sys.argv[1], encoding="utf-8") as handle:
        sys.stdout.write(convert(handle.read()))
