"""Builds the website pages from one template and the texts of both languages.

    python tools/build-site.py

site-src/page.html (template) + site-src/strings.json (en, tr)  ->  site/index.html, site/tr/index.html
{{t:key}} is a text of the page's language, {{v:key}} a value of the page (paths, links, icons).
Fails when a text is missing in one language or a placeholder is left over.
"""
import json
import re
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
SRC = ROOT / "site-src"
OUT = ROOT / "site"
VERSION = "6"  # bump when style.css / site.js / lang.js / fonts.css change (they are cached for 7 days)

ICON_DL = '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><path d="M12 3v12m0 0l-5-5m5 5l5-5M4 19h16"/></svg>'
ICON_WIN = '<svg viewBox="0 0 24 24" fill="currentColor" aria-hidden="true"><path d="M3 5.1l7.4-1v7.2H3zM11.3 4l9.7-1.4v8.7h-9.7zM3 12.6h7.4v7.2L3 18.8zM11.3 12.6H21v8.8l-9.7-1.4z"/></svg>'
ICON_APPLE = '<svg viewBox="0 0 24 24" fill="currentColor" aria-hidden="true"><path d="M16.37 12.6c-.02-2.2 1.8-3.26 1.88-3.31-1.03-1.5-2.62-1.7-3.18-1.73-1.35-.14-2.64.8-3.33.8-.69 0-1.74-.78-2.86-.76-1.47.02-2.83.86-3.59 2.18-1.53 2.66-.39 6.6 1.1 8.76.73 1.06 1.6 2.24 2.73 2.2 1.1-.04 1.51-.71 2.84-.71 1.32 0 1.7.71 2.86.69 1.18-.02 1.93-1.07 2.65-2.13.83-1.22 1.18-2.41 1.2-2.47-.03-.01-2.29-.88-2.3-3.52zM14.2 6.13c.6-.74 1.01-1.75.9-2.77-.87.04-1.93.58-2.55 1.31-.56.64-1.05 1.68-.92 2.67.97.08 1.97-.49 2.57-1.21z"/></svg>'
ICON_TERM = '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><rect x="3" y="4" width="18" height="16" rx="2"/><path d="M7 9l3 3-3 3M12 15h5"/></svg>'

PAGES = {
    "en": dict(out=OUT / "index.html", p="", canonical="https://portly.erdemsoftware.com/", root_attr=' data-root="1"',
               og_locale="en_US", og_alt="tr_TR", currency="USD", other_href="tr/", other_lang="tr", other_label="Türkçe"),
    "tr": dict(out=OUT / "tr" / "index.html", p="../", canonical="https://portly.erdemsoftware.com/tr/", root_attr="",
               og_locale="tr_TR", og_alt="en_US", currency="TRY", other_href="../", other_lang="en", other_label="English"),
}


def main():
    template = (SRC / "page.html").read_text(encoding="utf-8")
    strings = json.loads((SRC / "strings.json").read_text(encoding="utf-8"))
    keys_en, keys_tr = set(strings["en"]), set(strings["tr"])
    if keys_en != keys_tr:
        sys.exit("texts differ between languages: " + ", ".join(sorted(keys_en ^ keys_tr)))
    used = set(re.findall(r"\{\{t:([a-z0-9_]+)\}\}", template))
    missing = used - keys_en
    if missing:
        sys.exit("texts missing: " + ", ".join(sorted(missing)))
    for text in list(strings["en"].values()) + list(strings["tr"].values()):
        if '"' in text or "<" in text:
            sys.exit("a text contains a double quote or <: " + text)

    for lang, page in PAGES.items():
        values = dict(page, lang=lang, ver=VERSION, icon_dl=ICON_DL, icon_win=ICON_WIN, icon_apple=ICON_APPLE, icon_term=ICON_TERM)
        html = re.sub(r"\{\{t:([a-z0-9_]+)\}\}", lambda m: strings[lang][m.group(1)], template)
        html = re.sub(r"\{\{v:([a-z0-9_]+)\}\}", lambda m: str(values[m.group(1)]), html)
        left = re.findall(r"\{\{[^}]*\}\}", html)
        if left:
            sys.exit(f"{lang}: placeholders left: {left[:5]}")
        page["out"].parent.mkdir(parents=True, exist_ok=True)
        page["out"].write_text(html, encoding="utf-8", newline="\n")
        print(f"{page['out'].relative_to(ROOT)}  {len(html) // 1024} KB")
    unused = keys_en - used
    if unused:
        print("note: texts not used by the template:", ", ".join(sorted(unused)))


if __name__ == "__main__":
    main()
