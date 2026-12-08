import json
from pathlib import Path
r=Path(__file__).resolve().parents[1]
for p in ['CLAUDE.md','PROMPT.md','BUILD_STATUS.md','docs/DROP-ONE.md','docs/ACCEPTANCE.md','reference/README.md']:
    assert (r/p).is_file(), p
s=json.loads((r/'.claude/settings.json').read_text())
assert s['permissions']['defaultMode']=='default'
assert 'hooks' not in s
assert json.loads((r/'fixtures/cases.json').read_text())['synthetic'] is True
print('Drop One package checks passed; no application tests executed.')
