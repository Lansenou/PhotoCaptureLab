import re, sys

# Extract ASCII and UTF-16LE strings matching a pattern from a binary.
path, pat = sys.argv[1], re.compile(sys.argv[2], re.I)
data = open(path, 'rb').read()
seen = set()
for m in re.finditer(rb'[\x20-\x7e]{8,}', data):
    s = m.group().decode('ascii')
    if pat.search(s) and s not in seen:
        seen.add(s); print('A', hex(m.start()), s)
for m in re.finditer(rb'(?:[\x20-\x7e]\x00){8,}', data):
    s = m.group().decode('utf-16le')
    if pat.search(s) and s not in seen:
        seen.add(s); print('W', hex(m.start()), s)
