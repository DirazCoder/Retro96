// Differential probe: new region paths must match the reference interpreter.
// Correctness only (values printed as strings, compared across tiers).

// 1. Math inline in loops — exact values
function math_vals() {
  var out = "";
  var i = 0;
  while (i < 8) { out += Math.sin(i).toFixed(6) + "," + Math.cos(i).toFixed(6) + ","
      + Math.sqrt(i * 2).toFixed(6) + "," + Math.abs(i - 3) + "," + Math.floor(i / 2 + 0.5) + ";";
    i = i + 1; }
  return out;
}

// 2. replaced Math.sin mid-loop must deopt and call the custom function
function math_replaced() {
  var orig = Math.sin;
  var r = "";
  for (var i = 0; i < 6; i++) {
    if (i == 3) Math.sin = function (x) { return x * 100; };
    r += Math.sin(i) + ";";
  }
  Math.sin = orig;
  return r;
}

// 3. non-Number args coerce exactly like the builtin
function math_coerce() {
  return Math.sin("0.5") + ";" + Math.abs(true) + ";" + Math.abs(null) + ";"
    + Math.floor("2.7") + ";" + Math.abs(undefined) + ";" + Math.floor(-0.5) + ";" + Math.abs(-0) + ";" + Math.sqrt(-1);
}

// 4. non-Math object carrying a sin property (user function)
function math_userobj() {
  var o = { sin: function (x) { return x + 1; } };
  var s = 0;
  for (var i = 0; i < 5; i++) s += o.sin(i);
  return s;
}

// 5. plain object with numeric sin property read in loop (deopt on load)
function math_dataprop() {
  var o = { sin: 5 };
  var s = 0;
  for (var i = 0; i < 5; i++) s += o.sin + i;
  return s;
}

// 6. while + break + continue + global updates + labels
var gsum = 0;
function labels_and_flow() {
  var s = 0;
  outer: for (var i = 0; i < 10; i++) {
    for (var k = 0; k < 10; k++) {
      if (k == 7) continue outer;
      if (k == 3) break;
      s += k;
    }
    s += 100;
  }
  var j = 0;
  while (j < 20) {
    j++;
    if (j % 3 == 0) continue;
    if (j > 15) break;
    gsum += j;
  }
  try { s += 1; } finally { gsum += 1000; }
  return s + ":" + gsum + ":" + j;
}

// 7. do-while with break/continue and labeled continue
function dowhile_flow() {
  var s = "";
  var i = 0;
  outer: do {
    i++;
    var k = 0;
    do {
      k++;
      if (k == 2) continue;
      if (k == 4) break outer;
      s += k;
    } while (k < 6);
    s += "|" + i;
  } while (i < 5);
  return s + ":" + i;
}

// 8. Math results feeding string concatenation (tagged merge → deopt path)
function math_string_merge() {
  var s = "";
  for (var i = 0; i < 6; i++) {
    s += Math.abs(i - 3);
    if (i == 2) s += "x";
  }
  return s;
}

print(math_vals());
print(math_replaced());
print(math_coerce());
print(math_userobj());
print(math_dataprop());
print(labels_and_flow());
print(dowhile_flow());
print(math_string_merge());
