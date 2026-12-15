"""Splits the English signal descriptions of the Artemis database into text chunks to translate.

  python tools/sigid-tr/dump.py <data.sqlite> <out_dir> [max_chars_per_chunk]

Writes <out_dir>/names.json (index -> signal name) and <out_dir>/in_NNN.txt. In a chunk every signal is
  === <index> | <name>
  <the English description, as it is>
Translate a chunk into <code>_NNN.txt with the SAME markers ("=== <index>" on a line of its own, nothing else on that line)
and the description translated underneath. Keep the "### SUMMARY" and "### DETAILS" lines, the markdown (**, -, links),
the numbers and the technical names exactly as they are. Then run merge.py."""
import json
import os
import sqlite3
import sys

db = sqlite3.connect(sys.argv[1])
out = sys.argv[2]
limit = int(sys.argv[3]) if len(sys.argv) > 3 else 22000
os.makedirs(out, exist_ok=True)
rows = db.execute('select NAME, DESCRIPTION from signals order by NAME').fetchall()
json.dump({i: r[0] for i, r in enumerate(rows)}, open(os.path.join(out, 'names.json'), 'w', encoding='utf-8'), ensure_ascii=False)
chunk, size, n = [], 0, 0


def flush():
    global chunk, size, n
    if not chunk:
        return
    with open(os.path.join(out, 'in_%03d.txt' % n), 'w', encoding='utf-8', newline='\n') as f:
        for i, name, desc in chunk:
            f.write('=== %d | %s\n%s\n' % (i, name, (desc or '').replace('\r', '').strip()))
    n += 1
    chunk, size = [], 0


for i, (name, desc) in enumerate(rows):
    d = (desc or '').strip()
    if size + len(d) > limit and chunk:
        flush()
    chunk.append((i, name, d))
    size += len(d) + 40
flush()
print(len(rows), 'signals in', n, 'chunks')
