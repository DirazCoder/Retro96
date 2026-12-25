// Probe: dynamic-flow (try/finally) function with a while loop
function t_dyn_flow() {
  var i = 0, s = 0;
  while (i < 100000) { s = s + i; i = i + 1; }
  try { s = s + 1; } finally { }
  return s;
}
print(t_dyn_flow());
