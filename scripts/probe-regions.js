// Probe 1: which loop shapes currently form spec regions?
//   plain while / while+break / while+continue / do-while / global-update
//   while / while in a dynamic-flow function / Math.sin loop
function t_plain_while() {
  var i = 0, s = 0;
  while (i < 100000) { s = s + i; i = i + 1; }
  return s;
}
function t_while_break() {
  var i = 0, s = 0;
  while (i < 100000) { if (i == 99999) { s = s + 5; break; } s = s + i; i = i + 1; }
  return s;
}
function t_while_continue() {
  var i = 0, s = 0;
  while (i < 100000) { i = i + 1; if (i % 2 == 0) continue; s = s + 1; }
  return s;
}
function t_do_while() {
  var i = 0, s = 0;
  do { s = s + i; i = i + 1; } while (i < 100000);
  return s;
}
var gv = 1;
function t_global_update() {
  var i = 0;
  while (i < 100000) { gv = gv + i; i = i + 1; }
  return gv;
}
function t_dyn_flow() {
  // try/finally anywhere in the function disables flow-guard elision,
  // so this loop's tail carries ExitsLoop ops.
  var i = 0, s = 0;
  while (i < 100000) { s = s + i; i = i + 1; }
  try { s = s + 1; } finally { }
  return s;
}
function t_math_loop() {
  var i = 0, s = 0;
  while (i < 100000) { s = s + Math.sin(i) + Math.sqrt(i); i = i + 1; }
  return s;
}
print(t_plain_while());
print(t_while_break());
print(t_while_continue());
print(t_do_while());
print(t_global_update());
print(t_dyn_flow());
print(t_math_loop());
print(gv > 0);
