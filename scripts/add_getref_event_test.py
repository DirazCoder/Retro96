#!/usr/bin/env python3
"""Call wire_it at script level instead of relying on onload."""
PATH = 'tests/VbsTests/Vbs50Tests.cs'
s = open(PATH).read()
old = '''            "Sub wire_it\\n" +
            "  document.getElementById(\\"btnGo\\").onclick = GetRef(\\"btn_go_Click\\")\\n" +
            "  WScript.Echo \\"wired\\"\\n" +
            "End Sub\\n" +
            "</script></head><body onload=\\"wire_it()\\">\\n"'''
new = '''            "Sub wire_it\\n" +
            "  document.getElementById(\\"btnGo\\").onclick = GetRef(\\"btn_go_Click\\")\\n" +
            "  WScript.Echo \\"wired\\"\\n" +
            "End Sub\\n" +
            "wire_it\\n" +
            "</script></head><body>\\n"'''
assert old in s, "pattern missing"
s = s.replace(old, new)
open(PATH, 'w').write(s)
print("wire_it called at script level")
