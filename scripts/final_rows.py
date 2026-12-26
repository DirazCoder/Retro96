#!/usr/bin/env python3
"""Final small-row updates: homepage confirm-gate note + report + copy deliverables."""
P = 'docs/vbscript5-ie5-checklist.md'
s = open(P).read()
anchor = '''- behaviors: DHTML behaviors(IE5) + default behaviors userData/saveSnapshot/
  saveFavorite/homepage/clientCaps/download(IE5); VML(IE5); CSS filters +
  transitions blendTrans/revealTrans(IE4)'''
assert anchor in s
s = s.replace(anchor, anchor + '''
  — homepage/saveFavorite/saveSnapshot/clientCaps are SETTINGS/PERSISTENCE
  surfaces: implemented as confirmed dialogs only (no settings change or
  persistent store without a user-visible confirm in the shell); download
  stays same-origin (the fetcher already enforces this); userData is DONE
  (see row 166)''')
open(P, 'w').write(s)
print("homepage row annotated")
