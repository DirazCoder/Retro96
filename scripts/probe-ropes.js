// Rope + string semantics differential probe
function rope_build() {
  var s = "";
  for (var i = 0; i < 200; i++) {
    s += "abcdefgh";           // crosses the rope threshold immediately
    if (s.length > 48) s = s.substring(1);
  }
  return s + "|" + s.length;
}
function rope_truthy() {
  var s = "0123456789abcdefg" + "hijk";   // rope (27 chars)
  var t = "";
  if (s) t += "T"; else t += "F";
  if ("") t += "t"; else t += "f";
  var u = s;
  t += (u ? "T" : "F");
  return t;
}
function rope_eq() {
  var a = "0123456789" + "abcdefghijk";   // rope
  var b = "0123456789abcdefghijk";        // flat
  return (a == b) + "," + (a === b) + "," + (a < b) + "," + (a.indexOf("k")) + "," + a.charAt(11) + "," + a[3];
}
function rope_num() {
  var d = "12345678901" + "2";   // rope, all digits
  return (+d) + "," + (d * 1) + "," + (d - 0);
}
function rope_regex() {
  var s = "The quick brown " + "fox jumps over the lazy dog";   // rope
  return s.replace(/lazy/, "sleeping") + "||" + s.match(/q\w+/) + "||" + s.split(" ").length;
}
function rope_switch() {
  var s = "case" + "ValueTwo";   // rope "caseValueTwo"
  switch (s) {
    case "caseValueOne": return 1;
    case "caseValueTwo": return 2;
    default: return 0;
  }
}
function rope_join_index() {
  var s = "aaaaaaaaaaaaaaaa" + "bbbb";   // rope
  var out = "";
  for (var i = 0; i < s.length; i += 6) out += s.substring(i, i + 6) + ".";
  return out;
}
function char_cache() {
  var out = "";
  var s = "hello world";
  for (var i = 0; i < s.length; i++) out += s.charAt(i);
  return out + "|" + String.fromCharCode(65) + String.fromCharCode(233) + String.fromCharCode(120, 121);
}
function rope_deep() {
  // 5000-level left-leaning rope: flatten must be iterative, no stack overflow
  var s = "0123456789abcdefghij";   // 20 chars
  for (var i = 0; i < 5000; i++) s += "x";
  return s.length + "|" + s.charAt(4999) + "|" + s.substring(20, 25);
}
function rope_concat_num() {
  var s = "value:" + 42 + "!" + true + ":" + null;
  return s + "|" + s.length;
}
print(rope_build());
print(rope_truthy());
print(rope_eq());
print(rope_num());
print(rope_regex());
print(rope_switch());
print(rope_join_index());
print(char_cache());
print(rope_deep());
print(rope_concat_num());
