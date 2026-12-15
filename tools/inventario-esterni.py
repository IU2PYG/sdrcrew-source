#!/usr/bin/env python3
"""Inventario dei programmi esterni e delle librerie native che SDRCrew usa (ROADMAP_MP_1_ESTERNI.md, fase 0.1).

Cerca nel codice C# di src/ (escluse obj e bin):
  - i programmi esterni: i nomi passati a PlatformPaths.BundledTool / ToolIn / ExeName, i percorsi di AppPaths.*Exe
    e i nomi "qualcosa.exe" scritti a mano;
  - le librerie native chiamate con DllImport / LibraryImport;
  - i file che avviano processi (ProcessStartInfo / Process.Start), solo come informazione.

Uso:
  python tools/inventario-esterni.py            scrive la tabella (Markdown) sullo schermo
  python tools/inventario-esterni.py --write    la scrive anche in ESTERNI_INVENTARIO.md
  python tools/inventario-esterni.py --check    FALLISCE (uscita 1) se compare un programma o una libreria che non e'
                                                nell'elenco noto tools/inventario-esterni.noti.txt
  python tools/inventario-esterni.py --accept   aggiunge tutto cio' che e' stato trovato all'elenco noto
                                                (da fare a mano, dopo averlo deciso, e da citare nel registro di MP_1)
"""
import collections
import os
import re
import sys

HERE = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.dirname(HERE)
SRC = os.path.join(ROOT, "src")
KNOWN = os.path.join(HERE, "inventario-esterni.noti.txt")
OUT = os.path.join(ROOT, "ESTERNI_INVENTARIO.md")

SKIP_DIRS = {"obj", "bin", ".git"}
# nomi che non sono programmi nostri da lanciare (strumenti del sistema)
SYSTEM_TOOLS = {"explorer", "powershell", "cmd", "sh", "sysctl", "lspci", "system_profiler", "xdg-open", "open"}

RE_CALL = re.compile(r'PlatformPaths\.(?:BundledTool\(\s*"[^"]+"\s*,\s*"([^"]+)"|ToolIn\(\s*[^,]+,\s*"([^"]+)"|ExeName\(\s*"([^"]+)")')
RE_APPPATH = re.compile(r'AppPaths\.([A-Za-z0-9]+Exe)\b')
RE_EXE = re.compile(r'"([A-Za-z0-9_\-\.]+)\.exe"')
RE_TUPLE = re.compile(r'\("([A-Za-z0-9_\-]+)\.exe",')
RE_DLL = re.compile(r'(?:DllImport|LibraryImport)\(\s*(?:"([^"]+)"|([A-Za-z_][A-Za-z0-9_]*))')
RE_CONST_LIB = re.compile(r'const\s+string\s+(?:Lib|LibName|DllName|Dll)\s*=\s*"([^"]+)"')
RE_PROC = re.compile(r'ProcessStartInfo|Process\.Start\(')


def cs_files():
    for root, dirs, files in os.walk(SRC):
        dirs[:] = [d for d in dirs if d not in SKIP_DIRS]
        for f in files:
            if f.endswith(".cs"):
                yield os.path.join(root, f)


def appath_names():
    """AppPaths.cs: nome della proprieta' -> nome del programma."""
    out = {}
    p = os.path.join(SRC, "SDRCrew.Web", "Services", "AppPaths.cs")
    for line in open(p, encoding="utf-8-sig", errors="ignore"):
        m = re.search(r'public static string (\w+Exe)\s*=>.*?(?:BundledTool\(\s*"[^"]+"\s*,\s*"([^"]+)")', line)
        if m:
            out[m.group(1)] = m.group(2)
    return out


def scan():
    progs = collections.defaultdict(set)
    libs = collections.defaultdict(set)
    procs = set()
    paths = appath_names()
    for p in cs_files():
        rel = os.path.relpath(p, ROOT).replace("\\", "/")
        if rel.endswith("Services/AppPaths.cs") or rel.endswith("Services/PlatformPaths.cs"):
            continue
        text = open(p, encoding="utf-8-sig", errors="ignore").read()
        for m in RE_CALL.finditer(text):
            name = next(g for g in m.groups() if g)
            progs[re.sub(r"\.exe$", "", name)].add(rel)
        for m in RE_APPPATH.finditer(text):
            if m.group(1) in paths:
                progs[paths[m.group(1)]].add(rel)
        for m in RE_EXE.finditer(text):
            if "-windows-" not in m.group(1):  # nome di un file da scaricare, non un programma
                progs[m.group(1)].add(rel)
        for m in RE_TUPLE.finditer(text):
            progs[m.group(1)].add(rel)
        consts = RE_CONST_LIB.findall(text)
        for m in RE_DLL.finditer(text):
            names = [m.group(1)] if m.group(1) else consts
            for n in names:
                libs[re.sub(r"\.(dll|so|dylib)$", "", n.lower())].add(rel)
        if RE_PROC.search(text):
            procs.add(rel)
    for s in list(progs):
        if s.lower() in SYSTEM_TOOLS:
            del progs[s]
    return progs, libs, procs


def load_known():
    known = set()
    if os.path.exists(KNOWN):
        for line in open(KNOWN, encoding="utf-8"):
            line = line.split("#")[0].strip()
            if line:
                known.add(line)
    return known


def render(progs, libs, procs):
    L = []
    L.append("# Inventario dei programmi esterni e delle librerie native")
    L.append("")
    L.append("Generato da `tools/inventario-esterni.py` (non modificare a mano). Si aggiorna con `python tools/inventario-esterni.py --write`.")
    L.append("")
    L.append("## Programmi esterni (%d)" % len(progs))
    L.append("")
    L.append("| Programma | Dove viene usato |")
    L.append("|---|---|")
    for k in sorted(progs, key=str.lower):
        L.append("| `%s` | %s |" % (k, ", ".join("`%s`" % os.path.basename(f) for f in sorted(progs[k]))))
    L.append("")
    L.append("## Librerie native chiamate (%d)" % len(libs))
    L.append("")
    L.append("| Libreria | Dove viene usata |")
    L.append("|---|---|")
    for k in sorted(libs):
        L.append("| `%s` | %s |" % (k, ", ".join("`%s`" % os.path.basename(f) for f in sorted(libs[k]))))
    L.append("")
    L.append("## File che avviano processi (%d)" % len(procs))
    L.append("")
    L.append(", ".join("`%s`" % os.path.basename(f) for f in sorted(procs)))
    L.append("")
    return "\n".join(L)


def main():
    progs, libs, procs = scan()
    found = {"prog:" + k for k in progs} | {"lib:" + k for k in libs}
    known = load_known()
    if "--accept" in sys.argv:
        with open(KNOWN, "w", encoding="utf-8") as f:
            f.write("# Programmi e librerie gia' conosciuti (ROADMAP_MP_1_ESTERNI.md). Una riga per voce: prog:<nome> o lib:<nome>.\n")
            f.write("# Si aggiunge una voce solo dopo averla decisa, e si scrive nel registro di MP_1.\n")
            for k in sorted(found | known):
                f.write(k + "\n")
        print("Elenco noto aggiornato: %d voci" % len(found | known))
        return 0
    text = render(progs, libs, procs)
    if "--write" in sys.argv:
        open(OUT, "w", encoding="utf-8").write(text)
        print("Scritto", OUT)
    else:
        print(text)
    if "--check" in sys.argv:
        new = sorted(found - known)
        gone = sorted(known - found)
        if gone:
            print("Voci nell'elenco noto che non compaiono piu' (bene, si possono togliere con --accept dopo averle sistemate): " + ", ".join(gone))
        if new:
            print("ERRORE: voci nuove non presenti in tools/inventario-esterni.noti.txt: " + ", ".join(new))
            print("Se sono volute, decidilo, scrivilo nel registro di ROADMAP_MP_1_ESTERNI.md e lancia --accept.")
            return 1
        print("OK: nessun programma o libreria nuova (%d programmi, %d librerie)." % (len(progs), len(libs)))
    return 0


if __name__ == "__main__":
    sys.exit(main())
