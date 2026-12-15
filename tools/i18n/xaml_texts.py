"""English texts of {loc:T It='...', En='...'} in a XAML file (inside the quotes \' is an apostrophe and \\ a backslash)."""
import html
import re

BS = chr(92)
_PAT = re.compile(
    r"\{loc:T It='((?:[^'" + BS + BS + r"]|" + BS + BS + r".)*)',\s*En='((?:[^'" + BS + BS + r"]|" + BS + BS + r".)*)'\}")


def unquote(s):
    return re.sub(BS + BS + r"(.)", lambda m: m.group(1), html.unescape(s))


def pairs(xaml_text):
    """list of (italian, english)"""
    return [(unquote(m.group(1)), unquote(m.group(2))) for m in _PAT.finditer(xaml_text)]
